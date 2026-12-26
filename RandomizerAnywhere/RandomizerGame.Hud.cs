using System.Collections.Concurrent;
using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using TmEssentials;

namespace RandomizerAnywhere;

// The in-game HUD: map panel (top left), tile bar (top right), top finishers (right), event list
// (left, only with the event module on), checkpoint counter (bottom) and personal times (bottom
// right). Laid out and styled after Records Eyepiece (XAseco): the game's own Bgs1InRace/NavButton
// boxes, BgsPlayerCard title bars and highlight bars, Icons128x128_1 icons, line height 1.8.
//
// Everything is sent per player - the top finishers show the player's own place, and every player
// can fold or switch off parts (HudSettings) - as one <manialinks> page per player and update. A
// part that is off is sent as an empty manialink with its id, which removes it.
internal sealed partial class RandomizerGame
{
    [Flags]
    private enum HudSection
    {
        None = 0,
        Map = 1,
        Toolbar = 2,
        Top = 4,
        Event = 8,
        Cp = 16,
        Times = 32,
        Keys = 64,
        All = Map | Toolbar | Top | Event | Cp | Times | Keys,
    }

    // manialink ids - the first three are the ids the old widgets used, so the new ones replace them
    private const string HudMapId = "map_info";
    private const string HudCpId = "cp_counter";
    private const string HudTopId = "top10_panel";
    private const string HudToolbarId = "hud_toolbar";
    private const string HudEventId = "event_list";
    private const string HudTimesId = "hud_times";
    private const string HudKeysId = "hud_keys";

    // click actions, all >= ActionHudBase so they never reach the preset/history ranges
    private const int ActionHudBase = 1000;
    private const int ActionHudSkipVote = 1001;
    private const int ActionHudMapVoteHint = 1002;
    private const int ActionHudPresets = 1003;
    private const int ActionHudHistory = 1004;
    private const int ActionHudToggleAll = 1005;
    private const int ActionHudHelp = 1006;
    private const int ActionHudMenuClose = 1007;
    private const int ActionHudMenuReset = 1009;
    private const int ActionHudMenuToggleBase = 1200;
    private const string HudMenuId = "hud_menu";
    private const int ActionHudCollapseMap = 1010;
    private const int ActionHudCollapseTop = 1011;
    private const int ActionHudCollapseEvent = 1012;
    private const int ActionHudCollapseTimes = 1013;
    private const int ActionHudCpPosition = 1014;
    private const int ActionEventPagePrev = 1020;
    private const int ActionEventPageNext = 1021;
    private const int ActionEventRowBase = 1100;

    private const double LineHeight = 1.8;
    private const int EventRowsPerPage = 10;

    private readonly object hudGate = new();

    // this map's best time per player, the checkpoint times of that best run, and the run in progress
    private readonly Dictionary<string, int> mapBestTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int[]> mapBestCheckpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<int>> runCheckpoints = new(StringComparer.OrdinalIgnoreCase);

    // TMX details of the running map (author, difficulty, awards, WR), filled in from the side
    private int? currentMapDetailsTrackId;
    private TmxRules.TrackDetails? currentMapDetails;
    private string? currentMapRawName;

    private readonly ConcurrentDictionary<int, TmxRules.TrackDetails> eventMapDetails = new();

    // the event maps' names with their colours, as the map file has them (TMX only gives plain names)
    private readonly ConcurrentDictionary<int, string> eventMapRawNames = new();

    private string EventMapName(int trackId) =>
        eventMapRawNames.TryGetValue(trackId, out var raw) ? raw
        : eventMapDetails.TryGetValue(trackId, out var d) ? d.Name
        : $"TMX #{trackId}";
    private readonly ConcurrentDictionary<string, int> eventPage = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int[]> eventRowsShown = new(StringComparer.OrdinalIgnoreCase);

    private int mapsStartedCount;
    private DateTimeOffset? handledEventEnd;
    private const string EventResultsId = "event_results";
    private const int ActionEventResultsClose = 1030;
    private const string MapVoteWindowId = "map_vote_window";
    private const int ActionMapVoteClose = 1040;
    private const int ActionMapVotePrev = 1041;
    private const int ActionMapVoteNext = 1042;
    private const int ActionMapVoteRowBase = 1300;
    private const int ActionMapVoteSearch = 1043;
    private const int ActionMapVoteClear = 1044;
    private const int ActionMapVoteSort = 1045;
    private const int ActionMapVoteDiff = 1046;
    private const int ActionMapVoteAuthorBase = 1500;
    private const int ActionMapVoteLetterBase = 1600;
    private const string MapVoteEntryName = "map_search";
    // TMF sends no text from an entry box with a click (the callback is player, login, answer), so the
    // list is narrowed with buttons: first letter, difficulty, click on an author; /search for words
    private static readonly string[] MapVoteDifficulties = ["all", "Beginner", "Intermediate", "Expert", "Lunatic"];
    private const string MapVoteLetters = "#ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private readonly ConcurrentDictionary<string, int> mapVoteLetter = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> mapVoteDiff = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] MapVoteSortNames = ["list", "name", "author", "difficulty", "AT"];
    private readonly ConcurrentDictionary<string, string> mapVoteQuery = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> mapVoteSort = new(StringComparer.OrdinalIgnoreCase);
    // what the player typed into the search box, as the last click delivered it
    private readonly ConcurrentDictionary<string, string> mapVoteEntry = new(StringComparer.OrdinalIgnoreCase);
    private const int MapVoteRowsPerPage = 14;
    private readonly ConcurrentDictionary<string, int> mapVotePage = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int[]> mapVoteRowsShown = new(StringComparer.OrdinalIgnoreCase);
    private bool eventDoneAnnounced;
    private int? cachedMaxPlayers;

    private bool HudAvailable => !config.IsLegacyServer;

    private static string Inv(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Esc(string text) => SecurityElement.Escape(text) ?? string.Empty;

    private static string FormatTime(int ms) => ms <= 0 ? "--" : new TimeInt32(ms).ToString();

    // ---- state updates ----

    private void ResetHudForNewMap()
    {
        lock (hudGate)
        {
            mapBestTimes.Clear();
            mapBestCheckpoints.Clear();
            runCheckpoints.Clear();
            currentMapDetails = null;
            currentMapDetailsTrackId = null;
            mapsStartedCount++;
        }
    }

    // CheckpointIndex counts on across laps; the run starts over when it is 0 again
    private void RecordCheckpointTime(string login, int checkpointIndex, int time)
    {
        lock (hudGate)
        {
            if (checkpointIndex == 0 || !runCheckpoints.TryGetValue(login, out var run))
            {
                run = [];
                runCheckpoints[login] = run;
            }

            while (run.Count <= checkpointIndex)
            {
                run.Add(0);
            }

            run[checkpointIndex] = time;
        }
    }

    // split of this checkpoint against the same checkpoint of the player's best run on this map
    private int? CheckpointSplit(string login, int checkpointIndex)
    {
        lock (hudGate)
        {
            if (mapBestCheckpoints.TryGetValue(login, out var best) && checkpointIndex < best.Length
                && runCheckpoints.TryGetValue(login, out var run) && checkpointIndex < run.Count)
            {
                return run[checkpointIndex] - best[checkpointIndex];
            }

            return null;
        }
    }

    // a finish: keeps the best time and that run's checkpoints. True when it is a new best.
    private bool RecordMapFinishTime(string login, int time)
    {
        if (time <= 0)
        {
            return false;
        }

        lock (hudGate)
        {
            if (mapBestTimes.TryGetValue(login, out var best) && best <= time)
            {
                return false;
            }

            mapBestTimes[login] = time;
            if (runCheckpoints.TryGetValue(login, out var run))
            {
                mapBestCheckpoints[login] = [.. run];
            }

            return true;
        }
    }

    // Called from the PlayerFinish callback for every finish, before the auto-skip logic.
    private async Task OnHudFinishAsync(string login, int time, CancellationToken cancellationToken)
    {
        if (time <= 0)
        {
            // a restart or give-up: the counter starts over at 0
            if (playerCheckpointIndex.TryRemove(login, out _))
            {
                await SendHudAsync(login, HudSection.Cp, cancellationToken);
            }

            return;
        }

        RecordMapFinishTime(login, time);

        if (eventMode.Enabled && eventMode.EndedAt is null && !EventStartPending && currentMapTrackId is { } trackId && eventMode.IsListed(trackId))
        {
            if (await eventMode.RecordFinishAsync(trackId, login, GetRawNickname(login), time))
            {
                var name = eventMapDetails.TryGetValue(trackId, out var d) ? d.Name : $"#{trackId}";
                var left = eventMode.OpenMaps.Count;
                await SendMessageAsync(eventMode.Everyday
                    ? $"$FC0» {GetNicknameOrLogin(login)}$z$FC0 finished {name} ({FormatTime(time)}) - upload the replay to TMX! {left} open map(s) left."
                    : $"$FC0» Event: {GetNicknameOrLogin(login)}$z$FC0 finished {name} first ({FormatTime(time)}) - {left} map(s) left.", cancellationToken);

                if (left == 0 && !eventMode.Everyday && eventMode.UsesTmxSource && await EventListGrewOnTmxAsync(cancellationToken))
                {
                    await SendMessageAsync($"$FC0» New maps were uploaded to TMX - {eventMode.OpenMaps.Count} more to go!", cancellationToken);
                }
                else if (left == 0)
                {
                    await eventMode.TryEndAsync();
                }
            }
        }

        await BroadcastHudAsync(HudSection.Times, cancellationToken);
    }

    // ---- sending ----

    private async Task SendHudAsync(string login, HudSection sections, CancellationToken cancellationToken)
    {
        if (!HudAvailable || sections == HudSection.None)
        {
            return;
        }

        var page = BuildHudPage(login, sections);
        await client.SendManialinkPageToLoginAsync(login, page, cancellationToken: cancellationToken);
    }

    private async Task BroadcastHudAsync(HudSection sections, CancellationToken cancellationToken)
    {
        if (!HudAvailable)
        {
            return;
        }

        IReadOnlyList<PlayerSummary> players;
        try
        {
            players = await client.GetPlayersAsync(cancellationToken);
            lastPolledPlayers = players;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            players = lastPolledPlayers;
        }

        foreach (var player in players)
        {
            try
            {
                await SendHudAsync(player.Login, sections, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // a player who just left - the others still get theirs
                Diagnostics.Trace($"hud send to {player.Login} failed: {ex.Message}");
            }
        }
    }

    // TMX details for the running map, from the side - BeginRace never waits for TMX
    private void FetchCurrentMapDetailsInBackground(int trackId)
    {
        RunInBackground($"loading the TMX details of map {trackId}", async () =>
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(appToken);
            budget.CancelAfter(TrackMetaBudget);
            var details = await tmxRules.GetTrackDetailsAsync(trackId, budget.Token);

            if (currentMapTrackId != trackId)
            {
                return;
            }

            lock (hudGate)
            {
                currentMapDetails = details;
                currentMapDetailsTrackId = trackId;
            }

            await BroadcastHudAsync(HudSection.Map | HudSection.Times, appToken);
        });
    }

    // the event list changed (hand edit, TMX refresh, a finish here or on another server)
    private void OnEventChanged()
    {
        RunInBackground("refreshing the event list", async () =>
        {
            await LoadEventMapDetailsAsync(appToken);
            await BroadcastHudAsync(HudSection.Event | HudSection.Toolbar | HudSection.Top, appToken);

            if (eventMode.EndedAt is { } ended && handledEventEnd != ended)
            {
                handledEventEnd = ended;
                await RunEventEndAsync(appToken);
                return;
            }

            await SkipMapFinishedElsewhereAsync();
        });
    }

    // Two servers can end up on the same event map (a vote, or nothing else left). Once the other
    // one finishes it, it is done for the event - this server moves on instead of playing it on.
    private async Task SkipMapFinishedElsewhereAsync()
    {
        if (!config.SourceFromEventList || !SessionActive || currentMapTrackId is not { } trackId
            || eventMode.GetFinish(trackId) is not { } finish
            || string.Equals(finish.Server, eventMode.ServerLabel, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var generation = mapGeneration;
        await RunUnderGameLockAsync($"skipping event map {trackId} finished on {finish.Server}", async token =>
        {
            if (mapGeneration != generation || currentMapTrackId != trackId || SwitchAlreadyClaimed || isAdvancingToNextMap)
            {
                return;
            }

            await SendMessageAsync($"$FC0» {finish.Nickname}$z$FC0 just finished this map on {finish.Server} ({FormatTime(finish.Time)}) - it's done, moving on.", token);
            await NextRandomMapAsync(goalReached: false, token);
        });
    }

    // /votemap with the event: never a map another server is playing right now, and with the
    // preset's MapVoteScope = "event" only the list's open maps. False = refused (and said why).
    private async Task<bool> CheckEventMapVoteAsync(string login, int trackId, CancellationToken cancellationToken)
    {
        if (!eventMode.Enabled)
        {
            return true;
        }

        if (eventMode.OtherServers().FirstOrDefault(s => s.TrackId == trackId) is { } other)
        {
            await SendMessageAsync(login, $"$F00That map is running on {other.Label} right now - join it there (event list, OTHER SERVERS).", cancellationToken);
            return false;
        }

        // an Unlimiter map on a server whose players may not have the mod (or the other way round)
        if (eventMode.AllMaps.FirstOrDefault(m => m.TrackId == trackId) is { } listed && !eventMode.PlaysHere(listed))
        {
            await SendMessageAsync(login, listed.Unlimiter
                ? "$F00That is an Unlimiter map - it runs on the Unlimiter server (list, OTHER SERVERS), not here."
                : "$F00This server plays only Unlimiter maps from the list.", cancellationToken);
            return false;
        }

        if (config.MapVoteScope == "event" && !eventMode.OpenMapsForThisServer.Any(m => m.TrackId == trackId))
        {
            await SendMessageAsync(login, eventMode.GetFinish(trackId) is { } done
                ? $"$F00That map is already done ({done.Nickname}$z$F00, {FormatTime(done.Time)})."
                : "$F00During the event only open maps from the event list can be voted - click one in the list.", cancellationToken);
            return false;
        }

        return true;
    }

    // Every event map is finished: the results for everyone, then (EventAfterPreset) back to
    // normal play. Runs once per server, when it first sees the shared end mark.
    private async Task RunEventEndAsync(CancellationToken cancellationToken)
    {
        var standings = eventMode.Standings();
        var span = eventMode.FinishSpan();
        var duration = span is { } s ? s.Last - s.First : TimeSpan.Zero;

        // with the XML head and <manialinks> like every other window - sent bare, the client drew the
        // boxes and medals but none of the text. Revealed in steps: the title, 3rd, 2nd, the winner.
        await SendMessageAsync($"$FC0» $o{eventMode.Title} is finished!$z$FC0 {eventMode.AllMaps.Count} maps in {(int)duration.TotalHours}:{duration.Minutes:00} h - the podium:", cancellationToken);
        await client.SendManialinkPageAsync(AsManialinkPage(BuildEventResultsWindow(stage: 0)), cancellationToken: cancellationToken);

        string[] places = ["$FC0» 1st and WINNER", "$CCD» 2nd", "$C84» 3rd"];
        for (var stage = 1; stage <= 3; stage++)
        {
            var rank = 4 - stage;
            if (standings.Count < rank)
            {
                continue;
            }

            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            await client.SendManialinkPageAsync(AsManialinkPage(BuildEventResultsWindow(stage)), cancellationToken: cancellationToken);
            var st = standings[rank - 1];
            await SendMessageAsync($"{places[rank - 1]}: {st.Nickname}$z$FFF with {st.Maps} map{(st.Maps == 1 ? "" : "s")}{(rank == 1 ? " - GG everyone!" : ".")}", cancellationToken);
        }

        await client.SendManialinkPageAsync(AsManialinkPage(BuildEventResultsWindow(stage: 3)), cancellationToken: cancellationToken);

        if (string.IsNullOrWhiteSpace(config.EventAfterPreset) || !config.SourceFromEventList)
        {
            return;
        }

        // time to look at the results before the next preset's map loads; then the window goes (it
        // comes back with /event)
        await Task.Delay(TimeSpan.FromSeconds(45), cancellationToken);
        await client.SendManialinkPageAsync($"<manialink id=\"{EventResultsId}\"></manialink>", cancellationToken: cancellationToken);
        await SendMessageAsync("$FC0» Type $FFF/event$FC0 to see the results again.", cancellationToken);

        await RunUnderGameLockAsync("switching to the preset after the event", async token =>
        {
            var name = ResolvePresetName(config.EventAfterPreset);
            var (preset, error) = LoadPresetForThisGame(name);
            if (preset is null)
            {
                Console.WriteLine($"Warning: EventAfterPreset '{config.EventAfterPreset}' can't be used - {error}. Staying on the event preset.");
                return;
            }

            var wasActive = SessionActive;
            if (wasActive)
            {
                ResetSessionStateForPresetSwitch();
            }

            var displayName = ApplyPreset(name, preset);
            await SendMessageAsync($"$FC0» Back to normal play: preset $FF0{ShortenPresetDisplayName(displayName)}$FC0.", token);

            if (wasActive)
            {
                await StartSessionAsync(token);
            }
        });
    }

    private async Task SearchAsync(int playerUid, string login, string[] args, CancellationToken cancellationToken)
    {
        if (!eventMode.Enabled || !HudAvailable)
        {
            await SendMessageAsync(login, "There is no open map list on this server.", cancellationToken);
            return;
        }

        var text = string.Join(' ', args).Trim();
        mapVoteQuery[login] = text[..Math.Min(text.Length, 40)];
        mapVoteEntry[login] = mapVoteQuery[login];
        mapVotePage[login] = 0;
        await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
    }

    private async Task EventAsync(int playerUid, string login, string[] args, CancellationToken cancellationToken)
    {
        if (!eventMode.Enabled)
        {
            await SendMessageAsync(login, "No event is running on this server.", cancellationToken);
            return;
        }

        if (await TryStartEventByHandAsync(login, args, cancellationToken))
        {
            return;
        }

        if (eventMode.EndedAt is not null && HudAvailable)
        {
            await ShowWindowAsync(login, BuildEventResultsWindow(), cancellationToken);
            return;
        }

        var standings = eventMode.Standings();
        var mine = standings.Select((st, i) => (st, i)).FirstOrDefault(x => x.st.Login.Equals(login, StringComparison.OrdinalIgnoreCase));
        await SendMessageAsync(login,
        [
            $"$FC0{eventMode.Title}$FFF: {eventMode.FinishedCount}/{eventMode.AllMaps.Count} maps done, {eventMode.OpenMaps.Count} open.",
            standings.Count == 0 ? "Nobody has finished an event map yet."
                : $"Leading: {standings[0].Nickname}$z$FFF ({standings[0].Maps})" + (mine.st is not null ? $" · you: #{mine.i + 1} ({mine.st.Maps})" : string.Empty),
        ], cancellationToken);
    }

    // The map vote window ("Map vote" in the map panel). With the event: the open maps this server
    // can play, with author, difficulty and AT, a click starts the vote; a map running on another
    // server is shown but not clickable. Without the event: how /votemap works.
    private string BuildMapVoteWindow(string login)
    {
        const double width = 64;
        var b = new StringBuilder();
        var maps = eventMode.Enabled && eventMode.EndedAt is null ? eventMode.OpenMapsForThisServer : [];

        if (maps.Count == 0)
        {
            const double h = 12;
            b.Append($"<manialink id=\"{MapVoteWindowId}\"><frame posn=\"{Inv(-width / 2)} {Inv(h / 2 + 4)} 20\">");
            AppendWindowHeader(b, width, h, "Vote for a map", ActionMapVoteClose);
            b.Append("<label posn=\"1.5 -4.5 0.02\" sizen=\"60 2\" textsize=\"1\" text=\"Type $FF0/votemap <TMX id>$FFF in the chat - the id is the number in the map's TMX link.\"/>");
            b.Append("<label posn=\"1.5 -6.8 0.02\" sizen=\"60 2\" textsize=\"1\" textcolor=\"CCCF\" text=\"The others then vote with Yes / No. The map loads right after a passed vote.\"/>");
            b.Append("</frame></manialink>");
            return b.ToString();
        }

        var query = mapVoteQuery.GetValueOrDefault(login, string.Empty);
        var sort = mapVoteSort.GetValueOrDefault(login, 0);
        var letter = mapVoteLetter.GetValueOrDefault(login, 0);
        var difficulty = mapVoteDiff.GetValueOrDefault(login, 0);
        var view = FilterAndSortOpenMaps(maps, query, sort, letter, difficulty);

        var pages = Math.Max(1, (view.Count + MapVoteRowsPerPage - 1) / MapVoteRowsPerPage);
        var page = Math.Clamp(mapVotePage.GetValueOrDefault(login, 0), 0, pages - 1);
        mapVotePage[login] = page;
        var shown = view.Skip(page * MapVoteRowsPerPage).Take(MapVoteRowsPerPage).ToArray();
        mapVoteRowsShown[login] = [.. shown.Select(m => m.TrackId)];
        var elsewhere = eventMode.OtherServers().Where(s => s.TrackId is not null).ToDictionary(s => s.TrackId!.Value, s => s.Label);

        var height = 14.4 + Math.Max(shown.Length, 1) * 2.2 + 3;
        b.Append($"<manialink id=\"{MapVoteWindowId}\"><frame posn=\"{Inv(-width / 2)} {Inv(height / 2 + 4)} 20\">");
        var title = view.Count == maps.Count ? $"Vote for a map $AAA· {maps.Count} open" : $"Vote for a map $AAA· {view.Count} of {maps.Count}";
        AppendWindowHeader(b, width, height, title, ActionMapVoteClose);
        b.Append("<label posn=\"1.5 -3.9 0.02\" sizen=\"60 2\" textsize=\"1\" scale=\"0.9\" textcolor=\"CCCF\" text=\"Click a map to start a vote.\"/>");

        // filter row: what is active, Clear, difficulty, sort
        b.Append("<quad posn=\"1 -6 0.01\" sizen=\"29 2.4\" style=\"BgsPlayerCard\" substyle=\"BgRacePlayerName\"/>");
        var active = new List<string>();
        if (letter > 0) { active.Add($"starts with $FF0{MapVoteLetters[letter]}$FFF"); }
        if (query.Length > 0) { active.Add($"$FF0{query}$FFF"); }
        var filterLine = active.Count > 0 ? string.Join(" · ", active) : "Pick a letter or an author, or $FF0/search words";
        b.Append($"<label posn=\"2 -6.5 0.03\" sizen=\"{Inv(27 / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" text=\"{Esc(filterLine)}\"/>");
        AppendSmallButton(b, 31, -6, 7, "Clear", ActionMapVoteClear);
        AppendSmallButton(b, 39, -6, 10, $"Diff: {MapVoteDifficulties[difficulty]}", ActionMapVoteDiff);
        AppendSmallButton(b, 50, -6, 11, $"Sort: {MapVoteSortNames[sort]}", ActionMapVoteSort);

        // letter bar
        for (var i = 0; i < MapVoteLetters.Length; i++)
        {
            var lx = 1.0 + i * 2.2;
            b.Append($"<quad posn=\"{Inv(lx)} -8.7 0.02\" sizen=\"2 2\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" action=\"{ActionMapVoteLetterBase + i}\"/>");
            b.Append($"<label posn=\"{Inv(lx + 1)} -9.15 0.03\" sizen=\"2 2\" halign=\"center\" textsize=\"1\" scale=\"0.75\" text=\"{(i == letter ? "$FC0" : "")}{MapVoteLetters[i]}\"/>");
        }

        // column heads
        b.Append("<label posn=\"4.5 -11.9 0.02\" sizen=\"20 2\" textsize=\"1\" scale=\"0.75\" textcolor=\"FC0F\" text=\"MAP\"/>");
        b.Append("<label posn=\"30 -11.9 0.02\" sizen=\"14 2\" textsize=\"1\" scale=\"0.75\" textcolor=\"FC0F\" text=\"AUTHOR\"/>");
        b.Append("<label posn=\"45 -11.9 0.02\" sizen=\"10 2\" textsize=\"1\" scale=\"0.75\" textcolor=\"FC0F\" text=\"DIFFICULTY\"/>");
        b.Append($"<label posn=\"{Inv(width - 1.5)} -11.9 0.02\" sizen=\"8 2\" halign=\"right\" textsize=\"1\" scale=\"0.75\" textcolor=\"FC0F\" text=\"AT\"/>");

        var y = -13.5;
        if (shown.Length == 0)
        {
            b.Append($"<label posn=\"4.5 {Inv(y - 0.35)} 0.02\" sizen=\"55 2\" textsize=\"1\" scale=\"0.9\" textcolor=\"F90F\" text=\"{Esc($"No open map matches \"{query}\".")}\"/>");
            y -= 2.2;
        }

        for (var i = 0; i < shown.Length; i++)
        {
            var map = shown[i];
            var d = eventMapDetails.GetValueOrDefault(map.TrackId);
            var busy = elsewhere.TryGetValue(map.TrackId, out var label);
            var here = map.TrackId == currentMapTrackId;

            b.Append($"<quad posn=\"0.8 {Inv(y)} 0.01\" sizen=\"{Inv(width - 1.6)} 2\" style=\"BgsPlayerCard\" substyle=\"{(here ? "BgCardSystem" : "ProgressBar")}\"{(busy || here ? string.Empty : $" action=\"{ActionMapVoteRowBase + i}\"")}/>");
            b.Append($"<label posn=\"3.6 {Inv(y - 0.35)} 0.02\" sizen=\"3 2\" halign=\"right\" textsize=\"1\" scale=\"0.9\" text=\"{page * MapVoteRowsPerPage + i + 1}.\"/>");
            b.Append($"<label posn=\"4.5 {Inv(y - 0.35)} 0.02\" sizen=\"{Inv(25 / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" text=\"{Esc(Fit(EventMapName(map.TrackId), 25, CharWidth1 * 0.9))}\"/>");
            b.Append($"<label posn=\"30 {Inv(y - 0.35)} 0.02\" sizen=\"{Inv(14 / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" textcolor=\"DDDF\" text=\"{Esc(d?.Author ?? "")}\"/>");
            if (d is not null)
            {
                b.Append($"<quad posn=\"29.6 {Inv(y)} 0.025\" sizen=\"14.6 2\" bgcolor=\"0000\" action=\"{ActionMapVoteAuthorBase + i}\"/>");
            }
            var status = here ? "$0F0playing here" : busy ? $"$FC0on {label}" : d is null ? string.Empty : DifficultyColorCode(d.DifficultyLabel) + d.DifficultyLabel;
            b.Append($"<label posn=\"45 {Inv(y - 0.35)} 0.02\" sizen=\"{Inv(11 / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" text=\"{Esc(status)}\"/>");
            b.Append($"<label posn=\"{Inv(width - 1.5)} {Inv(y - 0.35)} 0.02\" sizen=\"8 2\" halign=\"right\" textsize=\"1\" scale=\"0.9\" textcolor=\"3F5F\" text=\"{(d is null || d.AuthorTimeMs <= 0 ? "" : FormatTime(d.AuthorTimeMs))}\"/>");
            y -= 2.2;
        }

        y -= 0.4;
        b.Append($"<quad posn=\"1 {Inv(y)} 0.02\" sizen=\"2.4 2.4\" style=\"Icons64x64_1\" substyle=\"ArrowPrev\" action=\"{ActionMapVotePrev}\"/>");
        b.Append($"<label posn=\"{Inv(width / 2)} {Inv(y - 0.5)} 0.02\" sizen=\"20 2\" halign=\"center\" textsize=\"1\" textcolor=\"CCCF\" text=\"page {page + 1}/{pages}\"/>");
        b.Append($"<quad posn=\"{Inv(width - 3.4)} {Inv(y)} 0.02\" sizen=\"2.4 2.4\" style=\"Icons64x64_1\" substyle=\"ArrowNext\" action=\"{ActionMapVoteNext}\"/>");
        b.Append("</frame></manialink>");
        return b.ToString();
    }

    private static void AppendSmallButton(StringBuilder b, double x, double y, double width, string text, int action)
    {
        b.Append($"<quad posn=\"{Inv(x)} {Inv(y)} 0.02\" sizen=\"{Inv(width)} 2.4\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" action=\"{action}\"/>");
        b.Append($"<label posn=\"{Inv(x + width / 2)} {Inv(y - 0.55)} 0.03\" sizen=\"{Inv(width)} 2\" halign=\"center\" textsize=\"1\" scale=\"0.85\" text=\"{Esc(text)}\"/>");
    }

    // 'A'..'Z' for a name starting with that letter (any case), '#' for everything else
    private static char FirstLetter(string name)
    {
        var first = name.TrimStart().FirstOrDefault();
        return first is >= 'a' and <= 'z' ? char.ToUpperInvariant(first) : first is >= 'A' and <= 'Z' ? first : '#';
    }

    // The open maps matching every word of the query (in the map's name, its author, its
    // difficulty or its TMX id), in the chosen order. In memory, a few milliseconds for 40 000 maps.
    private List<EventMap> FilterAndSortOpenMaps(IReadOnlyList<EventMap> maps, string query, int sort, int letter = 0, int difficulty = 0)
    {
        IEnumerable<EventMap> result = maps;
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (letter > 0 && letter < MapVoteLetters.Length)
        {
            var wanted = MapVoteLetters[letter];
            result = result.Where(m => eventMapDetails.TryGetValue(m.TrackId, out var d) && FirstLetter(d.Name) == wanted);
        }

        if (difficulty > 0 && difficulty < MapVoteDifficulties.Length)
        {
            var wanted = MapVoteDifficulties[difficulty];
            result = result.Where(m => eventMapDetails.TryGetValue(m.TrackId, out var d) && d.DifficultyLabel.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        }

        if (words.Length > 0)
        {
            result = result.Where(m =>
            {
                eventMapDetails.TryGetValue(m.TrackId, out var d);
                var id = m.TrackId.ToString(CultureInfo.InvariantCulture);
                return words.All(w => id.Contains(w, StringComparison.Ordinal)
                    || (d is not null && (d.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
                        || d.Author.Contains(w, StringComparison.OrdinalIgnoreCase)
                        || d.DifficultyLabel.Contains(w, StringComparison.OrdinalIgnoreCase))));
            });
        }

        result = sort switch
        {
            1 => result.OrderBy(m => eventMapDetails.TryGetValue(m.TrackId, out var d) ? d.Name : "\uffff", StringComparer.OrdinalIgnoreCase),
            2 => result.OrderBy(m => eventMapDetails.TryGetValue(m.TrackId, out var d) ? d.Author : "\uffff", StringComparer.OrdinalIgnoreCase),
            3 => result.OrderBy(m => eventMapDetails.TryGetValue(m.TrackId, out var d) ? TmxRules.DifficultyRank(d.DifficultyLabel) : int.MaxValue),
            4 => result.OrderBy(m => eventMapDetails.TryGetValue(m.TrackId, out var d) && d.AuthorTimeMs > 0 ? d.AuthorTimeMs : int.MaxValue),
            _ => result,
        };

        return [.. result];
    }

    // Only one window at a time: opening one (HUD menu, history, presets, map vote, results) clears
    // the others, so they never stack with one hidden behind another.
    private static readonly string[] WindowIds = [PresetListManialinkId, HistoryManialinkId, HudMenuId, MapVoteWindowId, EventResultsId];

    private async Task ShowWindowAsync(string login, string windowManialink, CancellationToken cancellationToken)
    {
        var b = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><manialinks>");
        foreach (var id in WindowIds)
        {
            if (!windowManialink.Contains($"id=\"{id}\"", StringComparison.Ordinal))
            {
                b.Append("<manialink id=\"").Append(id).Append("\"></manialink>");
            }
        }

        b.Append(windowManialink).Append("</manialinks>");
        await client.SendManialinkPageToLoginAsync(login, b.ToString(), cancellationToken: cancellationToken);
    }

    private static void AppendWindowHeader(StringBuilder b, double width, double height, string title, int closeAction, string iconStyle = "Icons128x128_1", string iconSubstyle = "Challenge")
    {
        AppendShade(b, width, height, 7);
        b.Append($"<quad posn=\"0 0 0\" sizen=\"{Inv(width)} {Inv(height)}\" style=\"Bgs1InRace\" substyle=\"NavButton\"/>");
        b.Append($"<quad posn=\"0.4 -0.36 0.01\" sizen=\"{Inv(width - 0.8)} 2.6\" style=\"BgsPlayerCard\" substyle=\"BgRacePlayerName\"/>");
        b.Append($"<quad posn=\"0.7 0 0.02\" sizen=\"3 3\" style=\"{iconStyle}\" substyle=\"{iconSubstyle}\"/>");
        b.Append($"<label posn=\"4.2 -0.75 0.02\" sizen=\"{Inv(width - 9)} 2\" textsize=\"2\" text=\"{Esc(title)}\"/>");
        b.Append($"<quad posn=\"{Inv(width - 3.2)} -0.5 0.03\" sizen=\"2.4 2.4\" style=\"Icons64x64_1\" substyle=\"Close\" action=\"{closeAction}\"/>");
    }

    // The end of the event, shown on every server: the screen dims, the title, the numbers, then the
    // podium is revealed from 3rd to 1st (stage 1..3), the rest of the top 10 with the winner. A
    // Close button; the window stays until it is closed or the next preset loads.
    private string BuildEventResultsWindow(int stage = 3)
    {
        var standings = eventMode.Standings();
        var span = eventMode.FinishSpan();
        var duration = span is { } s ? s.Last - s.First : TimeSpan.Zero;
        const double width = 84;
        const double height = 62;
        const double left = -width / 2;
        const double top = 33;

        var b = new StringBuilder();
        // z 22: the client draws no text and no icons from z 25 up (quads like the medals it does) -
        // the window used to sit at 25 and showed boxes and medals only
        b.Append($"<manialink id=\"{EventResultsId}\"><frame posn=\"{Inv(left)} {Inv(top)} 22\">");

        // the whole screen a shade darker, the window on top
        b.Append($"<quad posn=\"{Inv(-64 - left)} {Inv(48 - top)} -0.02\" sizen=\"128 96\" bgcolor=\"000A\"/>");
        AppendShade(b, width, height, 10);
        b.Append($"<quad posn=\"0 0 0\" sizen=\"{Inv(width)} {Inv(height)}\" style=\"Bgs1InRace\" substyle=\"NavButton\"/>");
        b.Append($"<quad posn=\"0.4 -0.36 0.01\" sizen=\"{Inv(width - 0.8)} 3\" style=\"BgsPlayerCard\" substyle=\"BgRacePlayerName\"/>");
        b.Append("<quad posn=\"0.7 0 0.02\" sizen=\"3.4 3.4\" style=\"Icons128x128_1\" substyle=\"Rankings\"/>");
        b.Append($"<label posn=\"4.6 -0.8 0.02\" sizen=\"60 2\" textsize=\"2\" text=\"{Esc($"$o{eventMode.Title}")}\"/>");
        b.Append($"<quad posn=\"{Inv(width - 3.4)} -0.6 0.03\" sizen=\"2.6 2.6\" style=\"Icons64x64_1\" substyle=\"Close\" action=\"{ActionEventResultsClose}\"/>");

        b.Append($"<label posn=\"{Inv(width / 2)} -5 0.02\" sizen=\"80 5\" halign=\"center\" textsize=\"6\" text=\"$o$FC0EVENT FINISHED\"/>");
        var players = standings.Count;
        b.Append($"<label posn=\"{Inv(width / 2)} -11 0.02\" sizen=\"80 2\" halign=\"center\" textsize=\"2\" textcolor=\"DDDF\" text=\"{Esc($"{eventMode.AllMaps.Count} maps  $AAA·$DDD  {(int)duration.TotalHours}:{duration.Minutes:00} h  $AAA·$DDD  {players} player{(players == 1 ? "" : "s")} on the board")}\"/>");

        // podium blocks: 2nd left, 1st middle and highest, 3rd right; revealed 3rd, 2nd, 1st
        const double baseY = -45;
        (int Rank, double X, double H, string Medal, string Color)[] podium =
        [
            (2, width / 2 - 22, 10, "MedalSilver", "CCD"),
            (1, width / 2, 14, "MedalGold", "FC0"),
            (3, width / 2 + 22, 7, "MedalBronze", "C84"),
        ];
        foreach (var (rank, x, h, medal, color) in podium)
        {
            var blockTop = baseY + h;
            b.Append($"<quad posn=\"{Inv(x - 10)} {Inv(blockTop)} 0.01\" sizen=\"20 {Inv(h)}\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\"/>");
            b.Append($"<label posn=\"{Inv(x)} {Inv(blockTop - 1)} 0.02\" sizen=\"18 5\" halign=\"center\" textsize=\"5\" text=\"$o${color}{rank}\"/>");

            var revealed = stage >= 4 - rank;
            if (standings.Count < rank)
            {
                continue;
            }

            if (!revealed)
            {
                b.Append($"<label posn=\"{Inv(x)} {Inv(blockTop + 6)} 0.02\" sizen=\"18 4\" halign=\"center\" textsize=\"4\" textcolor=\"8888\" text=\"$o?\"/>");
                continue;
            }

            var st = standings[rank - 1];
            var winner = rank == 1;
            b.Append($"<quad posn=\"{Inv(x - (winner ? 3.5 : 3))} {Inv(blockTop + (winner ? 13.5 : 12))} 0.02\" sizen=\"{(winner ? 7 : 6)} {(winner ? 7 : 6)}\" style=\"MedalsBig\" substyle=\"{medal}\"/>");
            b.Append($"<label posn=\"{Inv(x)} {Inv(blockTop + (winner ? 6.3 : 5.2))} 0.02\" sizen=\"{(winner ? 26 : 20)} 3\" halign=\"center\" textsize=\"{(winner ? 4 : 3)}\" text=\"{Esc(st.Nickname)}\"/>");
            b.Append($"<label posn=\"{Inv(x)} {Inv(blockTop + 2.2)} 0.02\" sizen=\"20 2\" halign=\"center\" textsize=\"2\" text=\"{Esc($"${color}{st.Maps} map{(st.Maps == 1 ? "" : "s")}")}\"/>");
            if (winner)
            {
                b.Append($"<label posn=\"{Inv(x)} {Inv(blockTop + 16)} 0.02\" sizen=\"30 3\" halign=\"center\" textsize=\"3\" text=\"$o$FC0WINNER\"/>");
            }
        }

        // 4th to 10th, once the winner is out
        if (stage >= 3)
        {
            var rest = standings.Skip(3).Take(7).ToList();
            for (var i = 0; i < rest.Count; i++)
            {
                var colX = i < 4 ? 8.0 : width / 2 + 4;
                var ry = baseY - 1.5 - (i % 4) * 2.1;
                b.Append($"<label posn=\"{Inv(colX + 3)} {Inv(ry)} 0.02\" sizen=\"3 2\" halign=\"right\" textsize=\"1\" textcolor=\"AAAF\" text=\"{i + 4}.\"/>");
                b.Append($"<label posn=\"{Inv(colX + 4)} {Inv(ry)} 0.02\" sizen=\"22 2\" textsize=\"1\" text=\"{Esc(Fit(rest[i].Nickname, 22, CharWidth1))}\"/>");
                b.Append($"<label posn=\"{Inv(colX + 33)} {Inv(ry)} 0.02\" sizen=\"6 2\" halign=\"right\" textsize=\"1\" textcolor=\"FC0F\" text=\"{rest[i].Maps}\"/>");
            }
        }

        b.Append($"<quad posn=\"{Inv(width / 2 - 6)} {Inv(-height + 3.4)} 0.02\" sizen=\"12 2.6\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" action=\"{ActionEventResultsClose}\"/>");
        b.Append($"<label posn=\"{Inv(width / 2)} {Inv(-height + 2.8)} 0.03\" sizen=\"12 2\" halign=\"center\" textsize=\"1\" text=\"$FC0GG!\"/>");
        b.Append("</frame></manialink>");
        return b.ToString();
    }

    private static string AsManialinkPage(string manialink) => $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><manialinks>{manialink}</manialinks>";

    private async Task LoadEventMapDetailsAsync(CancellationToken cancellationToken)
    {
        LoadEventMapDetailsCacheOnce();

        if (tmxRules.CanUseWebsiteList && websiteFailingSince is null)
        {
            // the site's list carries names, authors and times; only the coloured names are left to read
            LoadEventMapRawNamesInBackground();
            return;
        }

        var missing = eventMode.AllMaps.Select(m => m.TrackId).Where(id => !eventMapDetails.ContainsKey(id)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        // many missing (first start with a big list): in the background, so the HUD loop is not held up
        if (missing.Count > BulkDetailsThreshold)
        {
            LoadEventMapDetailsInBackground(missing);
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            foreach (var (id, details) in await tmxRules.GetTrackDetailsBatchAsync(missing, budget.Token))
            {
                eventMapDetails[id] = details;
            }

            await SaveEventMapDetailsCacheAsync();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine($"Warning: couldn't load the event maps' names from TMX - {ex.Message}. Showing ids until the next try.");
        }

        LoadEventMapRawNamesInBackground();
    }

    private const int BulkDetailsThreshold = 150;

    // from this many missing maps one paged pass over the whole query (1000 per request) is cheaper
    // than asking for the missing ids 50 at a time
    private const int FullPassThreshold = 2000;

    // What TMX said about the open maps, kept on disk: a restart asks only for what is new instead
    // of everything again. Only the maps still on the list are written back.
    private sealed record CachedMapDetails(string Name, string Author, string Difficulty, int AuthorTimeMs);

    private bool eventDetailsCacheLoaded;

    private string EventMapDetailsCachePath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(eventMode.StateFile)) ?? ".", "event-map-details.json");

    private void LoadEventMapDetailsCacheOnce()
    {
        if (eventDetailsCacheLoaded)
        {
            return;
        }

        eventDetailsCacheLoaded = true;

        try
        {
            if (!File.Exists(EventMapDetailsCachePath))
            {
                return;
            }

            var cached = System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, CachedMapDetails>>(File.ReadAllText(EventMapDetailsCachePath));
            foreach (var (id, c) in cached ?? [])
            {
                eventMapDetails.TryAdd(id, new TmxRules.TrackDetails(c.Name, c.Author, c.Difficulty, 0, c.AuthorTimeMs, []));
            }

            Console.WriteLine($"Open maps: {eventMapDetails.Count} map(s) known from {EventMapDetailsCachePath}.");
        }
        catch (Exception ex)
        {
            // only a cache: ask TMX again
            Console.WriteLine($"Warning: couldn't read {EventMapDetailsCachePath} - {ex.Message}. Asking TMX instead.");
        }
    }

    private async Task SaveEventMapDetailsCacheAsync()
    {
        try
        {
            var open = eventMode.AllMaps.Select(m => m.TrackId).ToHashSet();
            var keep = eventMapDetails.Where(kv => open.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => new CachedMapDetails(kv.Value.Name, kv.Value.Author, kv.Value.DifficultyLabel, kv.Value.AuthorTimeMs));
            await AtomicFile.WriteAllTextAsync(EventMapDetailsCachePath, System.Text.Json.JsonSerializer.Serialize(keep));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: couldn't write {EventMapDetailsCachePath} - {ex.Message}");
        }
    }
    private const int RawNamesMaxMaps = 300;
    private int eventDetailsBulkLoading;

    private void LoadEventMapDetailsInBackground(List<int> missing)
    {
        if (Interlocked.Exchange(ref eventDetailsBulkLoading, 1) == 1)
        {
            return;
        }

        RunInBackground("loading the event maps' names (search index)", async () =>
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(appToken);
                budget.CancelAfter(TimeSpan.FromMinutes(10));
                var all = missing.Count > FullPassThreshold
                    ? await tmxRules.ListEventPoolDetailsAsync(budget.Token)
                    : await tmxRules.GetTrackDetailsBatchAsync(missing, budget.Token);
                foreach (var (id, details) in all)
                {
                    eventMapDetails[id] = details;
                }

                await SaveEventMapDetailsCacheAsync();
                Console.WriteLine($"Open maps: names, authors and times of {all.Count} map(s) loaded for the search ({missing.Count} were missing).");
            }
            catch (Exception ex) when (!appToken.IsCancellationRequested)
            {
                Console.WriteLine($"Warning: couldn't load the event maps' names from TMX - {ex.Message}. The search finds ids until the next try.");
            }
            finally
            {
                Interlocked.Exchange(ref eventDetailsBulkLoading, 0);
            }
        });
    }

    private int eventRawNamesLoading;

    // TMX's API only has plain names. The coloured one is in the map file: each event map is
    // downloaded once (it is needed on the event anyway), written next to the played maps and its
    // name read back through the game server. One map at a time, in the background; a failure
    // just leaves that map's plain name.
    private void LoadEventMapRawNamesInBackground()
    {
        // each name is a map download; for a list of thousands the plain TMX name has to do
        if (!HudAvailable || eventMode.AllMaps.Count > RawNamesMaxMaps || Interlocked.Exchange(ref eventRawNamesLoading, 1) == 1)
        {
            return;
        }

        RunInBackground("reading the event maps' coloured names", async () =>
        {
            try
            {
                var changed = false;
                foreach (var map in eventMode.AllMaps.Where(m => !eventMapRawNames.ContainsKey(m.TrackId)).ToList())
                {
                    try
                    {
                        using var budget = CancellationTokenSource.CreateLinkedTokenSource(appToken);
                        budget.CancelAfter(TimeSpan.FromSeconds(30));
                        var file = await tmxRules.GetMapGbxByIdAsync(map.TrackId, budget.Token);
                        // The game server remembers a map under the first path it saw, so when this
                        // map is played later it reports THIS file. The _tmx<id>_ marker lets the
                        // controller still tie it to its TMX id (else finishes on it are lost).
                        var path = Path.Combine("_RandomizerAny", "event", $"event_tmx{map.TrackId}_{config.MapFileExtension}");
                        await client.WriteFileAsync(path, file.Data, budget.Token);
                        var info = await client.GetChallengeInfoAsync(path, budget.Token);
                        if (!string.IsNullOrWhiteSpace(info.Name))
                        {
                            eventMapRawNames[map.TrackId] = TmLinkCodeRegex().Replace(info.Name, string.Empty);
                            changed = true;
                        }
                    }
                    catch (Exception ex) when (!appToken.IsCancellationRequested)
                    {
                        Diagnostics.Trace($"coloured name of event map {map.TrackId}: {ex.Message}");
                    }
                }

                if (changed)
                {
                    await BroadcastHudAsync(HudSection.Event, appToken);
                }
            }
            finally
            {
                Interlocked.Exchange(ref eventRawNamesLoading, 0);
            }
        });
    }

    // every 15 s: tiles (players, session time), the event list (other servers' maps) and, with the
    // event module on, this server's heartbeat in the shared state file
    private async Task HudLoopAsync(CancellationToken cancellationToken)
    {
        if (eventMode.Enabled)
        {
            handledEventEnd = eventMode.EndedAt;
            eventMode.Changed += OnEventChanged;
            await LoadEventMapDetailsAsync(cancellationToken);
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (eventMode.Enabled && eventMode.TmxRefreshDue && eventMode.EndedAt is null)
                {
                    await RefreshEventListAsync(cancellationToken);
                }

                if (eventMode.Enabled)
                {
                    await eventMode.PublishServerAsync(config.FavoriteLogin, currentMapTrackId, currentMapRawName is null ? null : StripTmCodes(currentMapRawName),
                        lastPolledPlayers.Count, cachedMaxPlayers ?? 0);
                }

                if (HudAvailable)
                {
                    await EnsureMaxPlayersAsync(cancellationToken);
                    await BroadcastHudAsync(HudSection.Toolbar | (eventMode.Enabled ? HudSection.Event : HudSection.None), cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Diagnostics.Trace($"hud loop: {ex.Message}");
            }

            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        }
    }

    // The 100% TMX site scans TMX; this server only reads the site's list. TMX is asked directly when
    // the site has been out of reach for hours (or there is no list to keep yet), and then no more
    // often than EventTmxRefreshMinutes.
    private static readonly TimeSpan WebsiteGrace = TimeSpan.FromHours(3);
    private DateTimeOffset? websiteFailingSince;
    private DateTimeOffset websiteRetryAfter;
    private DateTimeOffset lastTmxScan;

    private async Task RefreshEventListAsync(CancellationToken cancellationToken)
    {
        if (tmxRules.CanUseWebsiteList)
        {
            if (DateTimeOffset.UtcNow >= websiteRetryAfter)
            {
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    budget.CancelAfter(TimeSpan.FromSeconds(30));
                    var list = await tmxRules.FetchWebsiteOpenListAsync(budget.Token);
                    var ids = list.Ids.Where(id => !tmxRules.IsExcludedFromRotation(id)).ToArray();

                    // an empty or collapsed list is a broken sync, not 300 maps that all got a record.
                    // Compared with the maps still open here: AllMaps also holds every map finished
                    // during the event, and once more than half of them were done (Day Zero, 2026-12-11)
                    // a healthy site list looked "collapsed" and was refused on every refresh.
                    var known = eventMode.OpenMaps.Count;
                    if (ids.Length == 0 || (known >= 20 && ids.Length < known / 2))
                    {
                        throw new InvalidOperationException($"the site lists {ids.Length} open map(s) against {known} here");
                    }

                    foreach (var (id, details) in list.Details)
                    {
                        eventMapDetails[id] = details;
                    }

                    await eventMode.MergeTmxPoolAsync(ids, complete: true, list.UnlimiterIds);
                    if (!list.NotModified)
                    {
                        await SaveEventMapDetailsCacheAsync();
                    }

                    websiteFailingSince = null;
                    return;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    websiteFailingSince ??= DateTimeOffset.UtcNow;
                    websiteRetryAfter = DateTimeOffset.UtcNow.AddMinutes(2);
                    Console.WriteLine($"Warning: couldn't read the open list from {config.EventListUrl} - {ex.Message}. Keeping the current list.");
                }
            }

            var neverLoaded = eventMode.AllMaps.Count == 0;
            var goneForHours = websiteFailingSince is { } since && DateTimeOffset.UtcNow - since > WebsiteGrace;
            if (!(neverLoaded && websiteFailingSince is not null) && !goneForHours)
            {
                return;
            }
        }

        // TMX itself, however often the loop asks: no more than once per EventTmxRefreshMinutes
        if (DateTimeOffset.UtcNow - lastTmxScan < TimeSpan.FromMinutes(config.EventTmxRefreshMinutes))
        {
            return;
        }

        lastTmxScan = DateTimeOffset.UtcNow;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(90));
            var (ids, complete) = await tmxRules.ListEventPoolAsync(budget.Token);
            var unlimiter = await tmxRules.ListEventUnlimiterIdsAsync(budget.Token);
            await eventMode.MergeTmxPoolAsync([.. ids.Where(id => !tmxRules.IsExcludedFromRotation(id))], complete, unlimiter);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine($"Warning: couldn't refresh the event list from TMX - {ex.Message}. Keeping the current list.");
        }
    }

    private async Task EnsureMaxPlayersAsync(CancellationToken cancellationToken)
    {
        if (cachedMaxPlayers is not null)
        {
            return;
        }

        try
        {
            var result = await client.TracedCallAsync<Dictionary<string, object>>("GetMaxPlayers", [], cancellationToken);
            cachedMaxPlayers = result.TryGetValue("CurrentValue", out var v) && v is int max ? max : null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // the tile shows the count alone until it works
        }
    }

    // ---- clicks and /hud ----

    private async Task HandleHudActionAsync(int playerUid, string login, int answer, CancellationToken cancellationToken)
    {
        switch (answer)
        {
            case ActionHudSkipVote:
                await SkipAsync(playerUid, login, [], cancellationToken);
                return;
            case ActionHudMapVoteHint:
                await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
                return;
            case ActionMapVoteClose:
                await client.SendManialinkPageToLoginAsync(login, $"<manialink id=\"{MapVoteWindowId}\"></manialink>", cancellationToken: cancellationToken);
                return;
            case ActionMapVoteSearch:
                mapVoteQuery[login] = mapVoteEntry.TryGetValue(login, out var typed) ? typed.Trim()[..Math.Min(typed.Trim().Length, 40)] : mapVoteQuery.GetValueOrDefault(login, string.Empty);
                mapVotePage[login] = 0;
                await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
                return;
            case ActionMapVoteDiff:
                mapVoteDiff.AddOrUpdate(login, 1, (_, d) => (d + 1) % MapVoteDifficulties.Length);
                mapVotePage[login] = 0;
                await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
                return;
            case ActionMapVoteClear:
                mapVoteLetter.TryRemove(login, out _);
                mapVoteDiff.TryRemove(login, out _);
                mapVoteQuery.TryRemove(login, out _);
                mapVoteEntry.TryRemove(login, out _);
                mapVotePage[login] = 0;
                await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
                return;
            case ActionMapVoteSort:
                mapVoteSort.AddOrUpdate(login, 1, (_, s) => (s + 1) % MapVoteSortNames.Length);
                mapVotePage[login] = 0;
                await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
                return;
            case ActionMapVotePrev:
            case ActionMapVoteNext:
                mapVotePage.AddOrUpdate(login, _ => answer == ActionMapVoteNext ? 1 : 0,
                    (_, page) => Math.Max(0, page + (answer == ActionMapVoteNext ? 1 : -1)));
                await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
                return;
            case ActionHudPresets:
                await PresetsAsync(playerUid, login, [], cancellationToken);
                return;
            case ActionHudHistory:
                await HistoryAsync(playerUid, login, [], cancellationToken);
                return;
            case ActionHudToggleAll:
                await hudSettings.UpdateAsync(login, p => p.AllHidden = !p.AllHidden);
                await SendHudAsync(login, HudSection.All, cancellationToken);
                return;
            case ActionHudHelp:
                await ShowWindowAsync(login, BuildHudMenu(login), cancellationToken);
                return;
            case ActionHudMenuClose:
                await client.SendManialinkPageToLoginAsync(login, $"<manialink id=\"{HudMenuId}\"></manialink>", cancellationToken: cancellationToken);
                return;
            case ActionHudMenuReset:
                await hudSettings.UpdateAsync(login, p =>
                {
                    p.AllHidden = false;
                    p.Hidden.Clear();
                    p.Collapsed.Clear();
                    p.CpAboveClock = false;
                });
                await SendHudAsync(login, HudSection.All, cancellationToken);
                await ShowWindowAsync(login, BuildHudMenu(login), cancellationToken);
                return;
            case ActionHudCollapseMap:
                await ToggleCollapsedAsync(login, HudPart.Map, HudSection.Map, cancellationToken);
                return;
            case ActionHudCollapseTop:
                await ToggleCollapsedAsync(login, HudPart.Top, HudSection.Top, cancellationToken);
                return;
            case ActionHudCollapseEvent:
                await ToggleCollapsedAsync(login, HudPart.Event, HudSection.Event, cancellationToken);
                return;
            case ActionHudCollapseTimes:
                await ToggleCollapsedAsync(login, HudPart.Times, HudSection.Times, cancellationToken);
                return;
            case ActionHudCpPosition:
                await hudSettings.UpdateAsync(login, p => p.CpAboveClock = !p.CpAboveClock);
                await SendHudAsync(login, HudSection.Cp, cancellationToken);
                await ShowWindowAsync(login, BuildHudMenu(login), cancellationToken);
                return;
            case ActionEventResultsClose:
                await client.SendManialinkPageToLoginAsync(login, $"<manialink id=\"{EventResultsId}\"></manialink>", cancellationToken: cancellationToken);
                return;
            case ActionEventPagePrev:
            case ActionEventPageNext:
                eventPage.AddOrUpdate(login, _ => answer == ActionEventPageNext ? 1 : 0,
                    (_, page) => Math.Max(0, page + (answer == ActionEventPageNext ? 1 : -1)));
                await SendHudAsync(login, HudSection.Event, cancellationToken);
                return;
        }

        if (answer >= ActionHudMenuToggleBase && answer < ActionHudMenuToggleBase + 20 && Enum.IsDefined(typeof(HudPart), answer - ActionHudMenuToggleBase))
        {
            var part = (HudPart)(answer - ActionHudMenuToggleBase);
            await hudSettings.UpdateAsync(login, p =>
            {
                p.AllHidden = false;
                if (!p.Hidden.Remove(part))
                {
                    p.Hidden.Add(part);
                }
            });
            await SendHudAsync(login, HudSection.All, cancellationToken);
            await ShowWindowAsync(login, BuildHudMenu(login), cancellationToken);
            return;
        }

        var letterIndex = answer - ActionMapVoteLetterBase;
        if (letterIndex >= 0 && letterIndex < MapVoteLetters.Length)
        {
            mapVoteLetter.AddOrUpdate(login, letterIndex, (_, current) => current == letterIndex ? 0 : letterIndex);
            mapVotePage[login] = 0;
            await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
            return;
        }

        var authorRow = answer - ActionMapVoteAuthorBase;
        if (authorRow >= 0 && authorRow < MapVoteRowsPerPage && mapVoteRowsShown.TryGetValue(login, out var authorIds) && authorRow < authorIds.Length
            && eventMapDetails.TryGetValue(authorIds[authorRow], out var authorDetails))
        {
            mapVoteQuery[login] = authorDetails.Author[..Math.Min(authorDetails.Author.Length, 40)];
            mapVoteLetter.TryRemove(login, out _);
            mapVotePage[login] = 0;
            await ShowWindowAsync(login, BuildMapVoteWindow(login), cancellationToken);
            return;
        }

        var voteRow = answer - ActionMapVoteRowBase;
        if (voteRow >= 0 && voteRow < MapVoteRowsPerPage && mapVoteRowsShown.TryGetValue(login, out var voteIds) && voteRow < voteIds.Length)
        {
            await client.SendManialinkPageToLoginAsync(login, $"<manialink id=\"{MapVoteWindowId}\"></manialink>", cancellationToken: cancellationToken);
            await VoteMapAsync(playerUid, login, [voteIds[voteRow].ToString(CultureInfo.InvariantCulture)], cancellationToken);
            return;
        }

        var row = answer - ActionEventRowBase;
        if (row >= 0 && row < EventRowsPerPage && eventRowsShown.TryGetValue(login, out var ids) && row < ids.Length)
        {
            await VoteMapAsync(playerUid, login, [ids[row].ToString(CultureInfo.InvariantCulture)], cancellationToken);
        }
    }

    private async Task ToggleCollapsedAsync(string login, HudPart part, HudSection section, CancellationToken cancellationToken)
    {
        await hudSettings.UpdateAsync(login, p =>
        {
            if (!p.Collapsed.Remove(part))
            {
                p.Collapsed.Add(part);
            }
        });

        await SendHudAsync(login, section, cancellationToken);
    }

    private static readonly Dictionary<string, HudPart> HudPartNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["map"] = HudPart.Map,
        ["top"] = HudPart.Top,
        ["finishers"] = HudPart.Top,
        ["event"] = HudPart.Event,
        ["list"] = HudPart.Event,
        ["cp"] = HudPart.Cp,
        ["checkpoints"] = HudPart.Cp,
        ["times"] = HudPart.Times,
        ["toolbar"] = HudPart.Toolbar,
        ["tiles"] = HudPart.Toolbar,
    };

    private async Task HudAsync(int playerUid, string login, string[] args, CancellationToken cancellationToken)
    {
        if (!HudAvailable)
        {
            await SendMessageAsync(login, "This server has no HUD widgets.", cancellationToken);
            return;
        }

        if (args.Length == 0)
        {
            await SendHudHelpAsync(login, cancellationToken);
            return;
        }

        var first = args[0].ToLowerInvariant();

        if (first is "on" or "off")
        {
            await hudSettings.UpdateAsync(login, p => p.AllHidden = first == "off");
        }
        else if (first == "reset")
        {
            await hudSettings.UpdateAsync(login, p =>
            {
                p.AllHidden = false;
                p.Hidden.Clear();
                p.Collapsed.Clear();
                p.CpAboveClock = false;
            });
        }
        else if (HudPartNames.TryGetValue(first, out var part))
        {
            var turnOn = args.Length > 1 ? args[1].Equals("on", StringComparison.OrdinalIgnoreCase) : !hudSettings.Get(login).Shows(part);
            await hudSettings.UpdateAsync(login, p =>
            {
                p.AllHidden = false;
                if (turnOn)
                {
                    p.Hidden.Remove(part);
                }
                else
                {
                    p.Hidden.Add(part);
                }
            });
            await SendMessageAsync(login, $"HUD: {first} is now {(turnOn ? "$0F0on" : "$F33off")}$FFF.", cancellationToken);
        }
        else
        {
            await SendHudHelpAsync(login, cancellationToken);
            return;
        }

        await SendHudAsync(login, HudSection.All, cancellationToken);
    }

    private async Task SendHudHelpAsync(string login, CancellationToken cancellationToken)
    {
        var prefs = hudSettings.Get(login);
        var off = prefs.Hidden.Count == 0 ? "none" : string.Join(", ", prefs.Hidden.Select(p => p.ToString().ToLowerInvariant()));
        await SendMessageAsync(login,
        [
            "$FC0HUD$FFF: $FF0F7$FFF or $FF0/hud off$FFF/$FF0on$FFF hides/shows everything, $FF0/hud reset$FFF restores the default.",
            $"Single parts: $FF0/hud map|top|event|cp|times|toolbar off$FFF (or on). Off right now: {off}.",
        ], cancellationToken);
    }

    // The HUD menu (tile "HUD" or /hud without arguments shows the chat help): every part with an
    // on/off switch, plus "reset". Kept per player in HudSettings like the "-" folding.
    private string BuildHudMenu(string login)
    {
        var prefs = hudSettings.Get(login);
        (HudPart Part, string Name, string Note)[] parts =
        [
            (HudPart.Map, "Current map", "name, author, AT, TMX, votes"),
            (HudPart.Top, "Top finishers", "top 10 and your place"),
            (HudPart.Event, "Event list", "open maps, other servers"),
            (HudPart.Cp, "Checkpoint counter", "CP and split to your best"),
            (HudPart.Times, "Personal times", "PB, server best, TMX WR"),
            (HudPart.Toolbar, "Tile bar", "players, preset, links"),
        ];

        const double width = 40;
        var height = 6.6 + parts.Length * 2.6 + 2.6 + 3.2;

        var b = new StringBuilder();
        b.Append($"<manialink id=\"{HudMenuId}\"><frame posn=\"{Inv(-width / 2)} {Inv(height / 2 + 2)} 20\">");
        AppendWindowHeader(b, width, height, "HUD settings", ActionHudMenuClose, "Icons128x128_1", "Advanced");
        b.Append("<label posn=\"1.2 -3.6 0.02\" sizen=\"42 2\" textsize=\"1\" scale=\"0.85\" textcolor=\"CCCF\" text=\"Saved for your login. F7 hides or shows everything at once.\"/>");

        var y = -6.0;
        foreach (var (part, name, note) in parts)
        {
            var on = !prefs.Hidden.Contains(part);
            b.Append($"<quad posn=\"0.8 {Inv(y)} 0.01\" sizen=\"{Inv(width - 1.6)} 2.3\" style=\"BgsPlayerCard\" substyle=\"ProgressBar\"/>");
            b.Append($"<label posn=\"1.6 {Inv(y - 0.4)} 0.02\" sizen=\"14 2\" textsize=\"1\" text=\"{Esc(name)}\"/>");
            b.Append($"<label posn=\"15.5 {Inv(y - 0.5)} 0.02\" sizen=\"{Inv(15 / 0.8)} 2\" textsize=\"1\" scale=\"0.8\" textcolor=\"AAAF\" text=\"{Esc(note)}\"/>");
            b.Append($"<quad posn=\"{Inv(width - 7.2)} {Inv(y - 0.25)} 0.02\" sizen=\"5.8 1.8\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" action=\"{ActionHudMenuToggleBase + (int)part}\"/>");
            b.Append($"<label posn=\"{Inv(width - 4.3)} {Inv(y - 1.15)} 0.03\" sizen=\"5.6 2\" halign=\"center\" valign=\"center\" textsize=\"1\" text=\"{(on ? "$3F5ON" : "$F33OFF")}\"/>");
            y -= 2.6;
        }

        // where the checkpoint counter sits
        b.Append($"<quad posn=\"0.8 {Inv(y)} 0.01\" sizen=\"{Inv(width - 1.6)} 2.3\" style=\"BgsPlayerCard\" substyle=\"ProgressBar\"/>");
        b.Append($"<label posn=\"1.6 {Inv(y - 0.4)} 0.02\" sizen=\"20 2\" textsize=\"1\" text=\"Checkpoint counter position\"/>");
        b.Append($"<quad posn=\"{Inv(width - 13.2)} {Inv(y - 0.25)} 0.02\" sizen=\"11.8 1.8\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" action=\"{ActionHudCpPosition}\"/>");
        b.Append($"<label posn=\"{Inv(width - 7.3)} {Inv(y - 1.15)} 0.03\" sizen=\"11.6 2\" halign=\"center\" valign=\"center\" textsize=\"1\" text=\"{(prefs.CpAboveClock ? "$FC0above the timer" : "$FC0left of the timer")}\"/>");
        y -= 2.6;

        y -= 0.4;
        b.Append($"<quad posn=\"0.8 {Inv(y)} 0.02\" sizen=\"12 2.2\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" action=\"{ActionHudToggleAll}\"/>");
        b.Append($"<label posn=\"6.8 {Inv(y - 1.1)} 0.03\" sizen=\"12 2\" halign=\"center\" valign=\"center\" textsize=\"1\" text=\"{(prefs.AllHidden ? "Show all (F7)" : "Hide all (F7)")}\"/>");
        b.Append($"<quad posn=\"13.4 {Inv(y)} 0.02\" sizen=\"9 2.2\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" action=\"{ActionHudMenuReset}\"/>");
        b.Append($"<label posn=\"17.9 {Inv(y - 1.1)} 0.03\" sizen=\"9 2\" halign=\"center\" valign=\"center\" textsize=\"1\" text=\"Reset\"/>");
        b.Append("</frame></manialink>");
        return b.ToString();
    }

    // ---- page building ----

    private string BuildHudPage(string login, HudSection sections)
    {
        var prefs = hudSettings.Get(login);
        var b = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><manialinks>");

        void Part(HudSection section, HudPart? part, string id, Func<string> build)
        {
            if (!sections.HasFlag(section))
            {
                return;
            }

            var visible = part is not { } p ? !prefs.AllHidden : prefs.Shows(p);
            var body = visible ? build() : string.Empty;
            b.Append("<manialink id=\"").Append(id).Append("\">").Append(body).Append("</manialink>");
        }

        Part(HudSection.Map, HudPart.Map, HudMapId, () => BuildMapPanel(prefs.Collapsed.Contains(HudPart.Map)));
        Part(HudSection.Toolbar, HudPart.Toolbar, HudToolbarId, BuildToolbar);
        Part(HudSection.Top, HudPart.Top, HudTopId, () => BuildTopFinishers(login, prefs.Collapsed.Contains(HudPart.Top)));
        Part(HudSection.Event, HudPart.Event, HudEventId, () => BuildEventPanel(login, prefs.Collapsed.Contains(HudPart.Event)));
        Part(HudSection.Cp, HudPart.Cp, HudCpId, () => BuildCheckpointCounter(login));
        Part(HudSection.Times, HudPart.Times, HudTimesId, () => BuildTimesBlock(login, prefs.Collapsed.Contains(HudPart.Times)));

        if (sections.HasFlag(HudSection.Keys))
        {
            // F7 (actionkey 3) toggles the whole HUD, like Records Eyepiece - the quad itself is off screen
            b.Append("<manialink id=\"").Append(HudKeysId).Append("\">")
                .Append($"<quad posn=\"70 70 1\" sizen=\"0 0\" action=\"{ActionHudToggleAll}\" actionkey=\"3\"/>")
                .Append("</manialink>")
                // TMF's own map name/author top right sat under the tile bar - the map panel replaces it
                .Append("<custom_ui><challenge_info visible=\"false\"/></custom_ui>");
        }

        b.Append("</manialinks>");
        return b.ToString();
    }

    // background box, title bar, icon, title and the fold button - Records Eyepiece's widget header
    // A dark layer under a NavButton box. A plain rectangle showed its square corners outside the
    // box's rounded ones, and a second NavButton on top added no darkness at all - so the layer is
    // three rectangles with the corners cut off, which stay inside the rounding.
    // The dark layer under a box: one image in exactly the box's size, a rounded rectangle that
    // sits inside the NavButton frame (see ShadeImage). bgcolor quads can only be square: one
    // showed corners, cut ones showed steps, stacked thin ones showed rings. If a player's game
    // can't fetch the image, the box is just the plain NavButton.
    private static string shadeBaseUrl = string.Empty;

    private static void AppendShade(StringBuilder b, double width, double height, int alpha)
    {
        b.Append($"<quad posn=\"0 0 -0.01\" sizen=\"{Inv(width)} {Inv(height)}\" image=\"{shadeBaseUrl}/shade/{ShadeImage.FileName(width, height, alpha)}\"/>");
    }

    private static void AppendWidgetFrame(StringBuilder b, double width, double height, string iconStyle, string iconSubstyle, string title, int? collapseAction, bool collapsed)
    {
        AppendBox(b, width, height);
        b.Append($"<quad posn=\"0.4 -0.36 0.01\" sizen=\"{Inv(width - 0.8)} 2\" style=\"BgsPlayerCard\" substyle=\"BgRacePlayerName\"/>");
        b.Append($"<quad posn=\"0.6 -0.1 0.02\" sizen=\"2.5 2.5\" style=\"{iconStyle}\" substyle=\"{iconSubstyle}\"/>");
        b.Append($"<label posn=\"3.4 -0.62 0.02\" sizen=\"{Inv(width - 6.5)} 2\" textsize=\"1\" text=\"{Esc(title)}\"/>");

        if (collapseAction is { } action)
        {
            b.Append($"<quad posn=\"{Inv(width - 2.4)} -0.5 0.03\" sizen=\"1.7 1.7\" style=\"Icons64x64_1\" substyle=\"{(collapsed ? "ArrowDown" : "ArrowUp")}\" action=\"{action}\"/>");
        }
    }

    // German time for the clock tile - the community plays from there. Manialinks can't run a
    // clock themselves, so the tile shows the time of the last HUD refresh (every 15 seconds).
    private static readonly TimeZoneInfo? ClockZone = FindClockZone();

    private static TimeZoneInfo? FindClockZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    private static (string Time, string Zone) ClockNow()
    {
        var utc = DateTimeOffset.UtcNow;
        if (ClockZone is null)
        {
            return (utc.ToString("HH:mm", CultureInfo.InvariantCulture), "UTC");
        }

        var local = TimeZoneInfo.ConvertTime(utc, ClockZone);
        return (local.ToString("HH:mm", CultureInfo.InvariantCulture), ClockZone.IsDaylightSavingTime(local) ? "CEST" : "CET");
    }

    private string AssetBaseUrl => $"http://{(string.IsNullOrWhiteSpace(config.PublicHost) ? "localhost" : config.PublicHost)}:{config.ReplayServerPort}";

    private string ShortPresetName()
    {
        var name = config.LastPreset?.DisplayName;
        return string.IsNullOrWhiteSpace(name) ? "-" : ShortenPresetDisplayName(name);
    }

    // "100% TMX Project (TMUF Bay)" -> "100% TMX Bay", "100% TMX Project (TMNF)" -> "100% TMX"
    internal static string ShortenPresetDisplayName(string displayName)
    {
        var name = PresetGameSuffixRegex().Replace(displayName, m => m.Groups[1].Value.Length > 0 ? " " + m.Groups[1].Value : string.Empty);
        return name.Replace("100% TMX Project", "100% TMX", StringComparison.OrdinalIgnoreCase).Trim();
    }

    [GeneratedRegex(@"\s*\((?:TMNF|TMUF|ESWC|TMN)\s*([^)]*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex PresetGameSuffixRegex();

    private static string DifficultyColorCode(string difficultyLabel) => difficultyLabel switch
    {
        "Beginner" => "$0F0",
        "Intermediate" => "$0AF",
        "Expert" => "$FA0",
        "Lunatic" => "$F0F",
        _ => "$FFF",
    };

    // NavButton alone lets a bright track shine through; a light dark quad just inside its rounded
    // edge makes the text readable without turning the boxes black. Tiles get less of it, so
    // they match the game's own boxes (the "previous / best" panel top right).
    private static void AppendBox(StringBuilder b, double width, double height, string? attributes = null, int shade = 7)
    {
        AppendShade(b, width, height, shade);

        b.Append($"<quad posn=\"0 0 0\" sizen=\"{Inv(width)} {Inv(height)}\" style=\"Bgs1InRace\" substyle=\"NavButton\" {attributes ?? string.Empty}/>");
    }

    // Rendered width of text, in manialink units per plain character, measured on screenshots:
    // textsize 1 at scale 1 is about 0.5 units per character, textsize 2 about 0.75.
    private const double CharWidth1 = 0.5;
    private const double CharWidth2 = 0.75;

    // cut to fit the width, with "…" - a label never wraps or runs over the box edge
    private static string Fit(string text, double units, double unitsPerChar) => TruncateForDisplayWidth(text, units / unitsPerChar);

    // the pieces joined with " · ", wrapped onto as many lines as needed (each piece stays whole)
    private static List<string> WrapPieces(IReadOnlyList<string> pieces, double units, double unitsPerChar)
    {
        var lines = new List<string>();
        var current = string.Empty;
        foreach (var piece in pieces)
        {
            var candidate = current.Length == 0 ? piece : current + "$z$FFF · " + piece;
            if (current.Length > 0 && MeasureDisplayWidth(StripTmCodes(candidate), int.MaxValue, out _) * unitsPerChar > units)
            {
                lines.Add(current);
                current = piece;
            }
            else
            {
                current = candidate;
            }
        }

        if (current.Length > 0)
        {
            lines.Add(current);
        }

        return lines;
    }

    private const double MapPanelWidth = 20.8;

    private string BuildMapPanel(bool collapsed)
    {
        const double width = MapPanelWidth;
        const double inner = width - 1.6;
        var b = new StringBuilder();
        b.Append("<frame posn=\"-63.6 47.6 1\">");

        var title = $"Current Map $AAA· {ShortPresetName()}";

        if (collapsed)
        {
            AppendWidgetFrame(b, width, 2.8, "Icons128x128_1", "NewTrack", title, ActionHudCollapseMap, collapsed: true);
            b.Append("</frame>");
            return b.ToString();
        }

        TmxRules.TrackDetails? details;
        string? rawName;
        int? trackId;
        lock (hudGate)
        {
            details = currentMapDetailsTrackId == currentMapTrackId ? currentMapDetails : null;
            rawName = currentMapRawName;
            trackId = currentMapTrackId;
        }

        // the name is one line, cut with "…"; the details wrap onto a further line when an author
        // name or a tag is long
        var name = Fit(rawName ?? details?.Name ?? "Loading...", inner, CharWidth2);
        var infoLines = details is null
            ? [trackId is { } id ? $"TMX #{id}" : "not a TMX map"]
            : WrapPieces(
                [
                    $"by {Fit(details.Author, 12, CharWidth1 * 0.9)}",
                    $"{DifficultyColorCode(details.DifficultyLabel)}{details.DifficultyLabel}",
                    $"$FC0{details.Awards} award{(details.Awards == 1 ? "" : "s")}",
                    .. details.Tags.Take(1).Select(t => Fit(t, 8, CharWidth1 * 0.9)),
                ], inner, CharWidth1 * 0.9);

        var lapRace = currentMapLapRace;
        var height = 2.9 + 2.7 + infoLines.Count * 1.9 + 1.9 + (lapRace ? 2.5 : 0) + 2.7;
        AppendWidgetFrame(b, width, height, "Icons128x128_1", "NewTrack", title, ActionHudCollapseMap, collapsed: false);

        var y = -3.0;
        b.Append($"<label posn=\"0.8 {Inv(y)} 0.02\" sizen=\"{Inv(inner)} 2.6\" textsize=\"2\" text=\"{Esc(name)}\"/>");
        y -= 2.7;

        foreach (var line in infoLines)
        {
            b.Append($"<label posn=\"0.8 {Inv(y)} 0.02\" sizen=\"{Inv(inner / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" text=\"{Esc(line)}\"/>");
            y -= 1.9;
        }

        var authorTime = currentMap?.AuthorTime ?? details?.AuthorTimeMs ?? 0;
        // the game's own author medal in front of the author time
        var timesLine = $"$FFF{FormatTime(authorTime)}"
            + (details?.WrTimeMs is { } wr ? $"$z   $AAATMX WR $8DF{FormatTime(wr)}" : details is not null ? "$z   $AAANo TMX record yet" : string.Empty);
        b.Append($"<quad posn=\"0.6 {Inv(y + 0.25)} 0.02\" sizen=\"2.1 2.1\" style=\"MedalsBig\" substyle=\"MedalNadeo\"/>");
        b.Append($"<label posn=\"2.9 {Inv(y)} 0.02\" sizen=\"{Inv((inner - 2.1) / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" text=\"{Esc(timesLine)}\"/>");
        y -= 2.0;

        // Multilap: TimeAttack replays of lap maps aren't valid on TMX, Rounds mode makes them so.
        // The button runs /rounds (restarts the map in Rounds mode, back to TimeAttack next map).
        if (lapRace)
        {
            var lapsText = currentMapNbLaps > 0 ? $"{currentMapNbLaps} laps" : "laps";
            b.Append($"<label posn=\"0.8 {Inv(y - 0.2)} 0.02\" sizen=\"{Inv(10 / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" text=\"{Esc($"$F80Multilap $FFF· {lapsText}")}\"/>");
            if (roundsModeActive)
            {
                b.Append($"<label posn=\"{Inv(width - 0.8)} {Inv(y - 0.2)} 0.02\" sizen=\"{Inv(9 / 0.9)} 2\" halign=\"right\" textsize=\"1\" scale=\"0.9\" text=\"$3F5Rounds mode on\"/>");
            }
            // TM2/TM2020: TimeAttack already drives every lap, no Rounds switch
            else if (!client.IsManiaPlanet)
            {
                b.Append($"<quad posn=\"{Inv(width - 0.8 - 8.6)} {Inv(y)} 0.02\" sizen=\"8.6 2.2\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" action=\"{ActionRoundsAccept}\"/>");
                b.Append($"<label posn=\"{Inv(width - 0.8 - 4.3)} {Inv(y - 1.1)} 0.03\" sizen=\"8.6 2\" halign=\"center\" valign=\"center\" textsize=\"1\" scale=\"0.85\" text=\"$F80Rounds mode\"/>");
            }

            y -= 2.5;
        }

        // buttons: TMX logo, Skip vote, Map vote - the panel is exactly as wide as they need
        var x = 0.8;
        void Button(double w, string text, string attributes)
        {
            b.Append($"<quad posn=\"{Inv(x)} {Inv(y)} 0.02\" sizen=\"{Inv(w)} 2.2\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" {attributes}/>");
            b.Append($"<label posn=\"{Inv(x + w / 2)} {Inv(y - 1.1)} 0.03\" sizen=\"{Inv(w)} 2\" halign=\"center\" valign=\"center\" textsize=\"1\" scale=\"0.85\" text=\"{Esc(text)}\"/>");
            x += w + 0.4;
        }

        if (trackId is { } tmxId)
        {
            b.Append($"<quad posn=\"{Inv(x)} {Inv(y)} 0.02\" sizen=\"5.2 2.2\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\" url=\"{TrackPageLink(tmxId)}\"/>");
            b.Append($"<quad posn=\"{Inv(x + 0.5)} {Inv(y - 0.15)} 0.03\" sizen=\"4.2 1.9\" image=\"{AssetBaseUrl}/tmx-logo.png\"/>");
            x += 5.6;
        }

        Button(6.6, "Skip vote", $"action=\"{ActionHudSkipVote}\"");
        Button(6.6, "Map vote", $"action=\"{ActionHudMapVoteHint}\"");

        b.Append("</frame>");
        return b.ToString();
    }

    private string BuildToolbar()
    {
        const double tile = 4.6;
        const double gap = 0.3;
        const double height = 5.6;
        const double wideTile = 9.6;

        var host = string.IsNullOrWhiteSpace(config.PublicHost) ? "localhost" : config.PublicHost;
        var assetBaseUrl = $"http://{host}:{config.ReplayServerPort}";

        var openEventMaps = eventMode.Enabled && eventMode.AllMaps.Count > 0
            ? (eventMode.Everyday ? eventMode.OpenMapsForThisServer : eventMode.OpenMaps).Count
            : (int?)null;
        var players = lastPolledPlayers.Count;
        var session = sessionStopwatch is { } sw ? sw.Elapsed : (TimeSpan?)null;

        var tiles = new List<(double Width, Action<StringBuilder, double> Draw, string? Attributes)>
        {
            (tile, (b, w) => TileText(b, w, cachedMaxPlayers is { } max ? $"{players}/{max}" : players.ToString(CultureInfo.InvariantCulture), "PLAYERS"), null),
            (tile, (b, w) => TileText(b, w, openEventMaps is { } open ? open.ToString(CultureInfo.InvariantCulture) : mapsStartedCount.ToString(CultureInfo.InvariantCulture), openEventMaps is null ? "MAPS" : "OPEN"), openEventMaps is null ? null : $"action=\"{ActionHudMapVoteHint}\""),
            (tile, (b, w) => TileText(b, w, session is { } s ? $"{(int)s.TotalHours}:{s.Minutes:00}" : "--", "SESSION"), null),
            (tile, (b, w) => TileText(b, w, ClockNow().Time, ClockNow().Zone), null),
            (wideTile, (b, w) => TileText(b, w, ShortPresetName(), config.PresetLocked ? "PRESET · LOCKED" : "PRESET · VOTE"), config.PresetLocked ? null : $"action=\"{ActionHudPresets}\""),
            (tile, (b, w) => TileIcon(b, w, "style=\"Icons128x128_1\" substyle=\"LoadTrack\"", "HISTORY"), $"action=\"{ActionHudHistory}\""),
            (tile, (b, w) => TileIcon(b, w, $"image=\"{assetBaseUrl}/discord.png\"", "DISCORD"), $"url=\"{DiscordInviteUrlNoScheme}\""),
            (tile, (b, w) => TileIcon(b, w, $"image=\"{assetBaseUrl}/favorite.png\"", "FAVORITE"), $"manialink=\"{FavoriteServerUrl}\""),
            (tile, (b, w) => TileIcon(b, w, "style=\"Icons128x128_1\" substyle=\"Advanced\"", "HUD · F7"), $"action=\"{ActionHudHelp}\""),
        };

        // TM2/TM2020 have no tmtp:// favourites link
        if (client.IsManiaPlanet)
        {
            tiles.RemoveAll(t => t.Attributes?.Contains("addfavourite", StringComparison.Ordinal) == true);
        }

        var total = tiles.Sum(t => t.Width) + gap * (tiles.Count - 1);
        var sb = new StringBuilder();
        sb.Append($"<frame posn=\"{Inv(63.6 - total)} 47.6 1\">");

        var x = 0.0;
        foreach (var (w, draw, attributes) in tiles)
        {
            sb.Append($"<frame posn=\"{Inv(x)} 0 0\">");
            AppendBox(sb, w, height, attributes, shade: 5);
            draw(sb, w);
            sb.Append("</frame>");
            x += w + gap;
        }

        sb.Append("</frame>");
        return sb.ToString();

        static void TileText(StringBuilder b, double w, string value, string label)
        {
            b.Append($"<label posn=\"{Inv(w / 2)} -1.3 0.01\" sizen=\"{Inv(w - 0.4)} 2\" halign=\"center\" textsize=\"1\" text=\"{Esc(value)}\"/>");
            b.Append($"<label posn=\"{Inv(w / 2)} -3.7 0.01\" sizen=\"{Inv((w - 0.2) / 0.6)} 2\" halign=\"center\" textsize=\"1\" scale=\"0.6\" textcolor=\"FC0F\" text=\"{Esc(label)}\"/>");
        }

        static void TileIcon(StringBuilder b, double w, string iconAttributes, string label)
        {
            b.Append($"<quad posn=\"{Inv(w / 2 - 1.6)} -0.2 0.01\" sizen=\"3.2 3.2\" {iconAttributes}/>");
            b.Append($"<label posn=\"{Inv(w / 2)} -3.7 0.01\" sizen=\"{Inv((w - 0.2) / 0.6)} 2\" halign=\"center\" textsize=\"1\" scale=\"0.6\" textcolor=\"FC0F\" text=\"{Esc(label)}\"/>");
        }
    }

    // During an event (started, not the everyday list) the widget shows the event's ranking - maps
    // finished first per player, both servers together - instead of the all-time finishes, so there
    // is one ranking on screen and it is the one that counts.
    private bool ShowsEventRanking => eventMode.Enabled && !eventMode.Everyday && !EventStartPending && eventMode.AllMaps.Count > 0;

    private sealed record RankLine(int Finishes, string Nickname);

    private string BuildTopFinishers(string login, bool collapsed)
    {
        const double width = 15.5;
        List<RankLine> top;
        (int Position, int Finishes)? own;
        string widgetTitle;
        if (ShowsEventRanking)
        {
            var standings = eventMode.Standings();
            top = [.. standings.Take(10).Select(s => new RankLine(s.Maps, s.Nickname))];
            var index = standings.ToList().FindIndex(s => s.Login.Equals(login, StringComparison.OrdinalIgnoreCase));
            own = index >= 0 ? (index + 1, standings[index].Maps) : null;
            widgetTitle = "Event Ranking";
        }
        else
        {
            top = [.. leaderboard.GetTop(10).Select(e => new RankLine(e.Finishes, string.IsNullOrEmpty(e.RawNickname) ? e.LastNickname : e.RawNickname))];
            own = leaderboard.GetRank(login) is { } r ? (r.Position, r.Finishes) : null;
            widgetTitle = "Top Finishers";
        }

        var ownInTop = own is { } o && o.Position <= top.Count;
        var countWidth = RankCountWidth(Math.Max(top.Count > 0 ? top.Max(t => t.Finishes) : 0, own?.Finishes ?? 0));

        var b = new StringBuilder();
        b.Append($"<frame posn=\"{Inv(63.6 - width)} 23.5 1\">");

        if (collapsed)
        {
            AppendWidgetFrame(b, width, 2.8, "Icons128x128_1", "Rankings", widgetTitle, ActionHudCollapseTop, collapsed: true);
            b.Append("</frame>");
            return b.ToString();
        }

        var rows = top.Count + (own is not null && !ownInTop ? 1 : 0);
        var height = 3.3 + Math.Max(rows, 1) * LineHeight + (own is not null && !ownInTop ? 0.6 : 0) + 0.4;
        AppendWidgetFrame(b, width, height, "Icons128x128_1", "Rankings", widgetTitle, ActionHudCollapseTop, collapsed: false);

        // Records Eyepiece colours: top 3 yellow, ahead of you red, you green, behind you grey
        string CountColor(int position) =>
            own is { } me && position == me.Position ? "3F5F"
            : position <= 3 ? "FF0F"
            : own is { } me2 && position < me2.Position ? "F33F"
            : own is null ? "FFFF" : "CCCF";

        // dark bar behind the top 3, like the records widgets
        b.Append($"<quad posn=\"0.4 -2.6 0.01\" sizen=\"{Inv(width - 0.8)} {Inv(Math.Min(3, top.Count) * LineHeight + 0.3)}\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\"/>");

        var y = -2.75;
        for (var i = 0; i < top.Count; i++)
        {
            var position = i + 1;
            if (own is { } me && me.Position == position)
            {
                b.Append($"<quad posn=\"0.4 {Inv(y + 0.15)} 0.015\" sizen=\"{Inv(width - 0.8)} {Inv(LineHeight + 0.1)}\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\"/>");
            }

            AppendRankRow(b, y, position, top[i].Finishes, top[i].Nickname, CountColor(position), width, countWidth);
            y -= LineHeight;
        }

        if (top.Count == 0)
        {
            b.Append($"<label posn=\"1 {Inv(y)} 0.02\" sizen=\"{Inv(width - 2)} 2\" textsize=\"1\" scale=\"0.9\" textcolor=\"CCCF\" text=\"{(ShowsEventRanking ? "No event map done yet" : "No finishes yet")}\"/>");
        }

        if (own is { } mine && !ownInTop)
        {
            y -= 0.6;
            b.Append($"<quad posn=\"0.4 {Inv(y + 0.15)} 0.015\" sizen=\"{Inv(width - 0.8)} {Inv(LineHeight + 0.1)}\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\"/>");
            AppendRankRow(b, y, mine.Position, mine.Finishes, GetRawNickname(login), "3F5F", width, countWidth);
        }

        b.Append("</frame>");
        return b.ToString();
    }

    // the count column is as wide as the longest count shown (5 maps or 1234 finishes), the name
    // starts right after it
    private static double RankCountWidth(int maxCount) => maxCount.ToString(CultureInfo.InvariantCulture).Length * CharWidth1 * 0.9 + 0.7;

    private static void AppendRankRow(StringBuilder b, double y, int position, int count, string nickname, string countColor, double width, double countWidth = 3.5)
    {
        var nameX = 2.9 + countWidth;
        b.Append($"<label posn=\"2.6 {Inv(y)} 0.02\" sizen=\"2.4 2\" halign=\"right\" textsize=\"1\" scale=\"0.9\" text=\"{position}.\"/>");
        b.Append($"<label posn=\"2.9 {Inv(y)} 0.02\" sizen=\"{Inv(countWidth)} 2\" textsize=\"1\" scale=\"0.9\" textcolor=\"{countColor}\" text=\"{count}\"/>");
        b.Append($"<label posn=\"{Inv(nameX)} {Inv(y)} 0.02\" sizen=\"{Inv((width - nameX - 0.6) / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" text=\"{Esc(Fit(nickname, width - nameX - 0.6, CharWidth1 * 0.9))}\"/>");
    }

    private string BuildEventPanel(string login, bool collapsed)
    {
        if (!eventMode.Enabled || eventMode.AllMaps.Count == 0)
        {
            return string.Empty;
        }

        const double width = 17.5;
        var all = eventMode.AllMaps;
        var open = eventMode.Everyday ? eventMode.OpenMapsForThisServer : eventMode.OpenMaps;
        var winner = eventMode.EndedAt is not null ? eventMode.Standings().FirstOrDefault() : null;
        var title = eventMode.Everyday ? $"Open maps $AAA· {open.Count}"
            : winner is not null
            ? $"{Fit(eventMode.Title, 5, CharWidth1)} $AAA· $z{Fit(winner.Nickname, 5, CharWidth1)}"
            : $"{Fit(eventMode.Title, 6.5, CharWidth1)} $AAA· {all.Count - open.Count}/{all.Count}";

        if (EventStartPending)
        {
            title = $"{Fit(eventMode.Title, 6.5, CharWidth1)} $AAA· starts {EventStartClock()}";
        }

        var b = new StringBuilder();
        b.Append("<frame posn=\"-63.6 23.5 1\">");

        if (collapsed)
        {
            AppendWidgetFrame(b, width, 2.8, "Icons128x128_1", "Challenge", title, ActionHudCollapseEvent, collapsed: true);
            b.Append($"<quad posn=\"0.4 -0.1 0.06\" sizen=\"{Inv(width - 4.2)} 2.5\" bgcolor=\"0000\" action=\"{ActionHudMapVoteHint}\"/>");
            b.Append("</frame>");
            return b.ToString();
        }

        var pages = Math.Max(1, (open.Count + EventRowsPerPage - 1) / EventRowsPerPage);
        var page = Math.Clamp(eventPage.GetValueOrDefault(login, 0), 0, pages - 1);
        eventPage[login] = page;
        var shown = open.Skip(page * EventRowsPerPage).Take(EventRowsPerPage).ToArray();
        eventRowsShown[login] = [.. shown.Select(m => m.TrackId)];

        var others = eventMode.OtherServers();
        var recent = eventMode.RecentFinishes(3);
        var runningHere = currentMapTrackId;
        var runningElsewhere = others.Where(s => s.TrackId is not null).ToDictionary(s => s.TrackId!.Value, s => s.Label);

        var rowsHeight = Math.Max(shown.Length, 1) * LineHeight;
        var serversHeight = others.Count > 0 ? 2.2 + others.Count * LineHeight : 0;
        var recentHeight = recent.Count > 0 ? 2.2 + recent.Count * 2 * LineHeight : 0;
        var height = 3.3 + rowsHeight + 2.4 + serversHeight + recentHeight + 0.3;

        AppendWidgetFrame(b, width, height, "Icons128x128_1", "Challenge", title, ActionHudCollapseEvent, collapsed: false);
        b.Append($"<quad posn=\"0.4 -0.1 0.06\" sizen=\"{Inv(width - 4.2)} 2.5\" bgcolor=\"0000\" action=\"{ActionHudMapVoteHint}\"/>");

        var y = -2.75;
        if (shown.Length == 0)
        {
            b.Append($"<label posn=\"1 {Inv(y)} 0.02\" sizen=\"{Inv(width - 2)} 2\" textsize=\"1\" scale=\"0.9\" textcolor=\"3F5F\" text=\"All maps finished - GG!\"/>");
            y -= LineHeight;
        }

        const double nameX = 3.0;
        const double tagWidth = 4.4;
        var nameWidth = width - 0.8 - nameX - tagWidth - 0.3;

        for (var i = 0; i < shown.Length; i++)
        {
            var map = shown[i];
            var number = page * EventRowsPerPage + i + 1;
            eventMapDetails.TryGetValue(map.TrackId, out var d);
            var name = EventMapName(map.TrackId);
            var tag = map.TrackId == runningHere ? "$0F0here"
                : runningElsewhere.TryGetValue(map.TrackId, out var label) ? $"$FC0{Fit(label, tagWidth, CharWidth1 * 0.8)}"
                : map.Unlimiter ? "$F80Unlim."
                : d is not null ? $"$AAA{FormatTime(d.AuthorTimeMs)}" : string.Empty;

            if (map.TrackId == runningHere)
            {
                b.Append($"<quad posn=\"0.4 {Inv(y + 0.15)} 0.015\" sizen=\"{Inv(width - 0.8)} {Inv(LineHeight + 0.1)}\" style=\"BgsPlayerCard\" substyle=\"BgCardSystem\"/>");
            }

            // the whole row votes for the map
            b.Append($"<quad posn=\"0.4 {Inv(y + 0.15)} 0.016\" sizen=\"{Inv(width - 0.8)} {Inv(LineHeight)}\" bgcolor=\"0000\" action=\"{ActionEventRowBase + i}\"/>");
            b.Append($"<label posn=\"2.6 {Inv(y)} 0.02\" sizen=\"2.4 2\" halign=\"right\" textsize=\"1\" scale=\"0.9\" text=\"{number}.\"/>");
            b.Append($"<label posn=\"{Inv(nameX)} {Inv(y)} 0.02\" sizen=\"{Inv(nameWidth / 0.9)} 2\" textsize=\"1\" scale=\"0.9\" text=\"{Esc(Fit(name, nameWidth, CharWidth1 * 0.9))}\"/>");
            b.Append($"<label posn=\"{Inv(width - 0.8)} {Inv(y)} 0.02\" sizen=\"{Inv(tagWidth / 0.8)} 2\" halign=\"right\" textsize=\"1\" scale=\"0.8\" text=\"{Esc(tag)}\"/>");
            y -= LineHeight;
        }

        // pages
        y -= 0.3;
        b.Append($"<quad posn=\"0.8 {Inv(y + 0.1)} 0.02\" sizen=\"2 2\" style=\"Icons64x64_1\" substyle=\"ArrowPrev\" action=\"{ActionEventPagePrev}\"/>");
        b.Append($"<label posn=\"{Inv(width / 2)} {Inv(y - 0.2)} 0.02\" sizen=\"{Inv((width - 6) / 0.8)} 2\" halign=\"center\" textsize=\"1\" scale=\"0.8\" textcolor=\"CCCF\" text=\"{Esc($"{page + 1}/{pages} · {open.Count} open · click = vote")}\"/>");
        b.Append($"<quad posn=\"{Inv(width - 2.8)} {Inv(y + 0.1)} 0.02\" sizen=\"2 2\" style=\"Icons64x64_1\" substyle=\"ArrowNext\" action=\"{ActionEventPageNext}\"/>");
        y -= 2.1;

        if (others.Count > 0)
        {
            b.Append($"<label posn=\"1 {Inv(y)} 0.02\" sizen=\"{Inv((width - 2) / 0.8)} 2\" textsize=\"1\" scale=\"0.8\" textcolor=\"FC0F\" text=\"OTHER SERVERS $AAA· click = join\"/>");
            y -= 1.9;
            foreach (var server in others)
            {
                var mapName = server.TrackId is { } sid ? EventMapName(sid) : server.MapName ?? "-";
                b.Append($"<quad posn=\"0.4 {Inv(y + 0.15)} 0.016\" sizen=\"{Inv(width - 0.8)} {Inv(LineHeight)}\" bgcolor=\"0000\" manialink=\"{Esc(JoinUrl(server.Login))}\"/>");
                b.Append($"<label posn=\"1 {Inv(y)} 0.02\" sizen=\"{Inv(4 / 0.85)} 2\" textsize=\"1\" scale=\"0.85\" textcolor=\"FC0F\" text=\"{Esc(Fit(server.Label, 4, CharWidth1 * 0.85))}\"/>");
                b.Append($"<label posn=\"5.2 {Inv(y)} 0.02\" sizen=\"{Inv(7.6 / 0.85)} 2\" textsize=\"1\" scale=\"0.85\" text=\"{Esc(Fit(mapName, 7.6, CharWidth1 * 0.85))}\"/>");
                b.Append($"<label posn=\"{Inv(width - 0.8)} {Inv(y)} 0.02\" sizen=\"{Inv(3.6 / 0.8)} 2\" halign=\"right\" textsize=\"1\" scale=\"0.8\" text=\"{Esc($"{server.Players}/{server.MaxPlayers}")}\"/>");
                y -= LineHeight;
            }
        }

        if (recent.Count > 0)
        {
            y -= 0.3;
            b.Append($"<label posn=\"1 {Inv(y)} 0.02\" sizen=\"{Inv((width - 2) / 0.8)} 2\" textsize=\"1\" scale=\"0.8\" textcolor=\"FC0F\" text=\"JUST FINISHED\"/>");
            y -= 1.9;
            foreach (var (trackId, finish) in recent)
            {
                var mapName = EventMapName(trackId);
                var ago = DateTimeOffset.UtcNow - finish.At;
                var agoText = ago.TotalMinutes < 1 ? "now" : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes}m ago" : $"{(int)ago.TotalHours}h ago";

                // first line the map and when, second line who and in what time
                b.Append($"<label posn=\"1 {Inv(y)} 0.02\" sizen=\"{Inv(11.4 / 0.85)} 2\" textsize=\"1\" scale=\"0.85\" text=\"{Esc(Fit(mapName, 11.4, CharWidth1 * 0.85))}\"/>");
                b.Append($"<label posn=\"{Inv(width - 0.8)} {Inv(y)} 0.02\" sizen=\"{Inv(4.4 / 0.75)} 2\" halign=\"right\" textsize=\"1\" scale=\"0.75\" textcolor=\"AAAF\" text=\"{Esc(agoText)}\"/>");
                y -= LineHeight;
                b.Append($"<label posn=\"2 {Inv(y)} 0.02\" sizen=\"{Inv(9.4 / 0.8)} 2\" textsize=\"1\" scale=\"0.8\" text=\"{Esc(Fit(finish.Nickname, 9.4, CharWidth1 * 0.8))}\"/>");
                b.Append($"<label posn=\"{Inv(width - 0.8)} {Inv(y)} 0.02\" sizen=\"{Inv(5 / 0.8)} 2\" halign=\"right\" textsize=\"1\" scale=\"0.8\" text=\"{Esc($"$3F5{FormatTime(finish.Time)}")}\"/>");
                y -= LineHeight;
            }
        }

        b.Append("</frame>");
        return b.ToString();
    }

    // The checkpoint counter: "CP 3/6" (and "Lap 2/3" on a multilap map) with a bar under it. Up
    // to ten blue segments for the checkpoints (more checkpoints share a segment evenly: 20 CPs = 2
    // each, 12 CPs = 1 or 2) and one more for the finish or lap line, red until it is crossed,
    // green after. On a multilap map the bar starts over with every lap. Left of the race clock
    // by default, or centred above it (HUD menu).
    private string BuildCheckpointCounter(string login)
    {
        // a map with no checkpoints at all still gets the counter: "No CPs" and the finish segment
        if (currentMapCheckpointTotal is not { } total || total < 0)
        {
            return string.Empty;
        }

        int? index;
        int? split = null;
        lock (hudGate)
        {
            index = playerCheckpointIndex.TryGetValue(login, out var i) ? i : null;
            if (index is not null && runCheckpoints.TryGetValue(login, out var run) && run.Count > 0)
            {
                split = CheckpointSplit(login, run.Count - 1);
            }
        }

        var lapRace = currentMapLapRace;
        var laps = Math.Max(currentMapNbLaps, 1);

        // currentMapCheckpointTotal is already without the finish (RemoteClient.ToChallengeSummary
        // takes it off TMF's NbCheckpoints once, for everybody). Taking it off here again showed
        // "CP x/1" on a map with 2 checkpoints (seen live 2026-11-14 on 8177322).
        var checkpoints = total;
        var crossingsPerLap = checkpoints + 1;

        var lap = 1;
        var passed = 0;
        var lineCrossed = false;
        if (index is { } idx)
        {
            lap = Math.Min(idx / crossingsPerLap + 1, laps);
            var inLap = idx >= crossingsPerLap * laps ? crossingsPerLap - 1 : idx % crossingsPerLap;
            passed = Math.Min(inLap + 1, checkpoints);
            lineCrossed = inLap == checkpoints;
        }

        var splitText = split is { } s ? (s <= 0 ? $"  $3F5-{FormatSplit(-s)}" : $"  $F33+{FormatSplit(s)}") : string.Empty;
        var cpText = checkpoints == 0 ? "$FC0No CPs" : $"$FC0CP $FFF{passed}$AAA/{checkpoints}";
        var text = (lapRace && laps > 1 ? $"$FC0Lap $FFF{lap}$AAA/{laps}  " : string.Empty) + cpText + splitText;

        var width = lapRace && laps > 1 ? 13.0 : 9.0;
        const double height = 3.4;
        var aboveClock = hudSettings.Get(login).CpAboveClock;

        // Lower than this above the clock and the game's own timer panel covers the counter
        // (seen at -39.2; -37.4 was visible).
        var (x, y) = aboveClock ? (-width / 2, -37.8) : (-12.5 - width, -44.6);

        var b = new StringBuilder($"<frame posn=\"{Inv(x)} {Inv(y)} 1\">");
        AppendBox(b, width, height);
        b.Append($"<label posn=\"{Inv(width / 2)} -1.25 0.01\" sizen=\"{Inv((width - 0.6) / 0.9)} 2\" halign=\"center\" valign=\"center\" textsize=\"1\" scale=\"0.9\" text=\"{Esc(text)}\"/>");

        const double gap = 0.15;
        const double lineGap = 0.45;
        const double lineWidth = 0.9;
        var bars = Math.Min(checkpoints, 10);
        var barsWidth = width - 1.4 - (bars > 0 ? lineGap : 0) - lineWidth;
        var barWidth = bars > 0 ? (barsWidth - gap * (bars - 1)) / bars : 0;
        for (var i = 0; i < bars; i++)
        {
            var threshold = (int)Math.Round((i + 1) * (double)checkpoints / bars, MidpointRounding.AwayFromZero);
            var lit = passed >= threshold;
            b.Append($"<quad posn=\"{Inv(0.7 + i * (barWidth + gap))} -2.35 0.01\" sizen=\"{Inv(barWidth)} 0.45\" bgcolor=\"{(lit ? "39FF" : "FFF5")}\"/>");
        }

        // finish / lap line
        b.Append($"<quad posn=\"{Inv(width - 0.7 - lineWidth)} -2.35 0.01\" sizen=\"{Inv(lineWidth)} 0.45\" bgcolor=\"{(lineCrossed ? "3F5F" : "F33F")}\"/>");

        b.Append("</frame>");
        return b.ToString();
    }

    private static string FormatSplit(int ms) => (ms / 1000.0).ToString("0.00", CultureInfo.InvariantCulture);

    // personal best, server best and TMX record on this map - a widget like the others (title bar,
    // fold arrow), an icon per line and the TMX logo for the TMX record
    private string BuildTimesBlock(string login, bool collapsed)
    {
        int? own;
        int? best;
        int? wr;
        lock (hudGate)
        {
            own = mapBestTimes.TryGetValue(login, out var t) ? t : null;
            best = mapBestTimes.Count > 0 ? mapBestTimes.Values.Min() : null;
            wr = currentMapDetailsTrackId == currentMapTrackId ? currentMapDetails?.WrTimeMs : null;
        }

        const double width = 14;
        // below the top finishers even with ten rows and the player's own row (those end near y=0)
        var b = new StringBuilder($"<frame posn=\"{Inv(63.6 - width)} -22 1\">");

        if (collapsed)
        {
            AppendWidgetFrame(b, width, 2.8, "Icons128x128_1", "Race", "Times", ActionHudCollapseTimes, collapsed: true);
            b.Append("</frame>");
            return b.ToString();
        }

        AppendWidgetFrame(b, width, 9.3, "Icons128x128_1", "Race", "Times", ActionHudCollapseTimes, collapsed: false);

        (string Icon, string Label, string Value)[] rows =
        [
            ("style=\"MedalsBig\" substyle=\"MedalGold\"", "Your best", own is { } o ? "$3F5" + FormatTime(o) : "$AAA--"),
            ("style=\"Icons128x128_1\" substyle=\"Rankings\"", "Server", best is { } sb ? "$FF0" + FormatTime(sb) : "$AAA--"),
            ($"image=\"{AssetBaseUrl}/tmx-logo.png\"", string.Empty, wr is { } w ? "$8DF" + FormatTime(w) : "$AAA--"),
        ];

        var y = -3.1;
        foreach (var (icon, label, value) in rows)
        {
            var isLogo = label.Length == 0;
            b.Append(isLogo
                ? $"<quad posn=\"0.8 {Inv(y + 0.1)} 0.02\" sizen=\"4 1.8\" {icon}/>"
                : $"<quad posn=\"0.9 {Inv(y + 0.15)} 0.02\" sizen=\"1.9 1.9\" {icon}/>");
            if (!isLogo)
            {
                b.Append($"<label posn=\"3.2 {Inv(y)} 0.02\" sizen=\"6 2\" textsize=\"1\" scale=\"0.9\" textcolor=\"DDDF\" text=\"{Esc(label)}\"/>");
            }

            b.Append($"<label posn=\"{Inv(width - 0.9)} {Inv(y)} 0.02\" sizen=\"7 2\" halign=\"right\" textsize=\"1\" text=\"{Esc(value)}\"/>");
            y -= 2.0;
        }

        b.Append("</frame>");
        return b.ToString();
    }
}
