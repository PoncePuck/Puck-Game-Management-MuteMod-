// ScrambleVotes.cs - Votes to scramble the teams, and to start the game with scrambled teams
//
//   /sc,  /scramble,      /votescramble         [no | status]    and for admins  force | cancel
//   /ssc, /startscramble, /votestartscramble    the same
//
// A vote that passes only leaves a note, and Tick carries it out as soon as the teams can change: a goal being
// celebrated still needs its scorer in the right colors, and a finished game its winners.
//
//   warmup, break, replay    at once
//   play                     at once, and play goes on with a faceoff and the time that was left
//   goal                     once it has been celebrated
//   pause                    once the game resumes
//   shootout, game over      when the next game starts
//
// "Start and scramble" doesn't wait. It begins a new game, as the game's /vs does, whatever is going on.
//
// Ranked servers have neither vote, because their teams are set before the game. Nothing tells a server that it is
// one, so config/vote_scramble_config.json names a word to look for in the server's name.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

// config/vote_scramble_config.json. A file of its own, because muteconfig.json is rewritten with every mute.
public class ScrambleConfig
{
    public bool Scramble = true;
    public bool StartAndScramble = true;

    // How many players have to be on the teams before a vote can start
    public int MinPlayers = 4;

    // How long the teams are left alone after a scramble
    public int CooldownSeconds = 180;

    // No votes on a server that has this in its name. Empty: votes on every server.
    public string OffWhenServerNameHas = "ranked";

    public static ScrambleConfig Load()
    {
        string path = "vote_scramble_config.json";
        try
        {
            path = Path.Combine(MuteConfigManager.ConfigDir, path);
            if (File.Exists(path))
                return JsonConvert.DeserializeObject<ScrambleConfig>(File.ReadAllText(path)) ?? new ScrambleConfig();

            var fresh = new ScrambleConfig();
            File.WriteAllText(path, JsonConvert.SerializeObject(fresh, Formatting.Indented));
            return fresh;
        }
        catch (Exception e)
        {
            // Whoever wrote the file wanted something other than the defaults, so it is left as it is
            Debug.LogError($"[MuteMod] Can't use {path}, going by the defaults: {e.Message}");
            return new ScrambleConfig();
        }
    }
}

public static class ScrambleVotes
{
    private const string WHITE = ChatColors.WHITE;
    private const string ORANGE = ChatColors.ORANGE;
    private const string B = ChatColors.B, EB = ChatColors.EB, EC = ChatColors.EC;

    private sealed class Kind
    {
        public string Name, Title, HowTo, Question, Help;
        public string[] Commands;
        public bool StartsGame;
    }

    private static readonly Kind Scramble = new Kind
    {
        Name = VoteCommands.VOTE_NAME_PREFIX + "scramble",
        Title = "Scramble",
        HowTo = "use /sc or /scramble",
        Question = "Scramble the teams?",
        Help = "Start a vote to scramble the teams",
        Commands = new[] { "/sc", "/scramble", "/votescramble" },
    };

    private static readonly Kind StartAndScramble = new Kind
    {
        Name = VoteCommands.VOTE_NAME_PREFIX + "start-scramble",
        Title = "Start and scramble",
        HowTo = "use /ssc or /startscramble",
        Question = "Scramble the teams and start the game?",
        Help = "Start a vote to scramble the teams and start the game",
        Commands = new[] { "/ssc", "/startscramble", "/votestartscramble" },
        StartsGame = true,
    };

    private static ScrambleConfig config = new ScrambleConfig();

    // The scramble that has been decided on and waits for its moment
    private static Kind waiting;
    private static List<Player> goalies;
    private static bool saidWhen;
    private static float coolUntil;

    // Every frame on the server
    public static void Tick()
    {
        if (waiting == null) return;
        try { CarryOutWhenPossible(); }
        catch (Exception e)
        {
            waiting = null;
            Debug.LogError("[MuteMod] Scramble failed: " + e);
        }
    }

    public static void Disable()
    {
        waiting = null;
        if (lastRouter.TryGetTarget(out var router))
            foreach (string name in added) router.Remove(name);
        added.Clear();
        lastRouter.SetTarget(null);

        var votes = GameCompat.VoteManager;
        if (votes == null) return;
        votes.Server_CancelVotes(Scramble.Name);
        votes.Server_CancelVotes(StartAndScramble.Name);
    }

    // ---------------------------------------------------------------- commands
    //
    // The game sends every "/command" through a router that its mode builds for each session. These two are added
    // to that router, so /help lists them, and where there are no scramble votes the commands are unknown.

    private static readonly WeakReference<ChatCommandRouter> lastRouter = new WeakReference<ChatCommandRouter>(null);
    private static readonly List<string> added = new List<string>();

    [HarmonyPatch(typeof(ChatCommandRouter), nameof(ChatCommandRouter.Route))]
    private static class RoutePatch
    {
        private static void Prefix(ChatCommandRouter __instance)
        {
            try { RegisterWith(__instance); }
            catch (Exception e) { Debug.LogError("[MuteMod] Could not add the scramble commands: " + e); }
        }
    }

    private static void RegisterWith(ChatCommandRouter router)
    {
        if (lastRouter.TryGetTarget(out var known) && ReferenceEquals(known, router)) return;

        // A new router is a new session, so nothing is left over from the last one
        lastRouter.SetTarget(router);
        added.Clear();
        waiting = null;
        coolUntil = 0f;
        config = ScrambleConfig.Load();

        string whyNot = WhyNoVotesHere();
        if (whyNot != null)
        {
            Debug.Log("[MuteMod] No scramble votes: " + whyNot + ".");
            return;
        }

        if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "PoncePuck.VoteScramble"))
            Debug.LogWarning("[MuteMod] The VoteScramble mod is installed as well. It is part of MuteMod now, so remove it.");

        if (config.Scramble) Add(router, Scramble);
        // Only where the players can vote to start a game at all
        if (config.StartAndScramble && Knows(router, "/vs")) Add(router, StartAndScramble);
        Debug.Log("[MuteMod] Scramble votes: " + (added.Count > 0 ? string.Join(", ", added) : "none") + ".");
    }

    private static void Add(ChatCommandRouter router, Kind kind)
    {
        try
        {
            router.Add(new ChatCommand(kind.Commands, "[no | status]", kind.Help, (player, args) => Run(kind, player, args)));
            added.Add(kind.Commands[0]);
        }
        catch (ArgumentException)
        {
            // Another mod has a command of the same name already. It keeps it.
            Debug.Log($"[MuteMod] {kind.Commands[0]} already belongs to another mod.");
        }
    }

    private static bool Knows(ChatCommandRouter router, string name)
    {
        return AccessTools.Field(typeof(ChatCommandRouter), "commandsByName")?.GetValue(router) is Dictionary<string, ChatCommand> commands &&
               commands.ContainsKey(name);
    }

    private static string WhyNoVotesHere()
    {
        if (!config.Scramble && !config.StartAndScramble) return "both are switched off in vote_scramble_config.json";

        var serverManager = GameCompat.ServerManager;
        var server = serverManager != null ? serverManager.ServerConfig : null;
        string word = config.OffWhenServerNameHas;
        if (!string.IsNullOrWhiteSpace(word) && (server?.name ?? "").IndexOf(word.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
            return $"the server has \"{word.Trim()}\" in its name";

        if (server?.gameMode == "competitive" || !GlobalStateManager.GameModeClientConfig.AllowTeamAndPositionChanges)
            return "this game mode decides on the teams itself";
        return null;
    }

    private static void Run(Kind kind, Player player, string[] args)
    {
        switch (args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "")
        {
            case "": case "y": case "yes": StartOrAgree(kind, player); break;
            case "n": case "no": Disagree(kind, player); break;
            case "s": case "status": TellStatus(kind, player); break;
            case "f": case "force": if (AllowAdmin(player)) Force(kind, player); break;
            case "c": case "cancel": if (AllowAdmin(player)) CallOff(kind, player); break;
            default: TellUsage(kind, player); break;
        }
    }

    private static bool IsAdmin(Player player)
    {
        return player.IsServerAdmin || PlayerMutePlugin.IsAdmin(PlayerHelpers.GetSteamIdFromPlayer(player));
    }

    private static bool AllowAdmin(Player player)
    {
        if (IsAdmin(player)) return true;
        Tell(player, B + "Admin only." + EB);
        return false;
    }

    private static void StartOrAgree(Kind kind, Player player)
    {
        if (!TryGetVote(kind, out _))
        {
            string whyNot = PlayerUtils.IsPlayingTeam(player.Team) ? WhyNoVoteNow(kind) : "You must be on a team to start this vote.";
            if (whyNot != null) { Tell(player, whyNot); return; }
        }

        VoteCommands.CastOrStartVote(GameCompat.ChatManager, player, player.OwnerClientId, new VoteProposal(
            kind.Name, kind.Title, kind.HowTo, kind.Question, VoteCommands.PlayingTeams, () => Decide(kind)));
    }

    private static void Disagree(Kind kind, Player player)
    {
        if (TryGetVote(kind, out var vote))
            VoteCommands.ReportCastResult(GameCompat.ChatManager, player.OwnerClientId, GameCompat.VoteManager.Server_CastVote(vote.Id, player, false));
        else
            Tell(player, "There is no vote to say no to.");
    }

    private static void TellStatus(Kind kind, Player player)
    {
        if (TryGetVote(kind, out var vote))
        {
            int yes = VoteRegistry.CountBallots(vote.Id, VoteBallot.InFavour), no = VoteRegistry.CountBallots(vote.Id, VoteBallot.Against);
            Tell(player, $"{B}{kind.Title} vote:{EB} {yes} yes, {no} no. It passes with {VoteRegistry.GetRequiredVotes(vote.Id)} yes.");
        }
        else Tell(player, WhyNoVoteNow(kind) ?? $"No {kind.Title.ToLowerInvariant()} vote is running. Type {B}{kind.Commands[0]}{EB} to start one.");
    }

    private static void TellUsage(Kind kind, Player player)
    {
        string command = B + kind.Commands[0];
        string text = $"{command}{EB} starts the vote, or votes yes\n{command} no{EB} votes no\n{command} status{EB} shows how it stands";
        if (IsAdmin(player)) text += $"\n{command} force{EB} does it without a vote\n{command} cancel{EB} calls it off";
        Tell(player, text);
    }

    private static void Force(Kind kind, Player admin)
    {
        if (waiting != null) { Tell(admin, AlreadyWaiting); return; }
        if (!TeamScramble.CanMix(TeamScramble.PlayersOnTeams())) { Tell(admin, NoOtherSplit); return; }
        GameCompat.VoteManager.Server_CancelVotes(kind.Name);
        AnnounceAdmin(kind.StartsGame ? "started the game with scrambled teams" : "called for a scramble");
        Decide(kind);
    }

    private static void CallOff(Kind kind, Player admin)
    {
        bool running = TryGetVote(kind, out _);
        if (!running && waiting != kind) { Tell(admin, "There is nothing to call off."); return; }
        if (waiting == kind) waiting = null;
        GameCompat.VoteManager.Server_CancelVotes(kind.Name);
        if (!running) AnnounceAdmin("called off the scramble"); // The game announces a cancelled vote itself
    }

    // ---------------------------------------------------------------- the vote

    private const string AlreadyWaiting = "The teams are already about to be scrambled.";
    private const string NoOtherSplit = "These players can't be split into different teams.";

    private static string WhyNoVoteNow(Kind kind)
    {
        if (waiting != null) return AlreadyWaiting;

        int left = Mathf.CeilToInt(coolUntil - Time.realtimeSinceStartup);
        if (left > 0)
            return $"The teams were just scrambled. The next vote can start in {TimeUtils.FormatDuration(left)}"
                 + (kind.StartsGame ? ", and /vs starts the game with these teams." : ".");

        if (!kind.StartsGame && ShootoutRuns) return "The teams stay as they are during a shootout.";

        var players = TeamScramble.PlayersOnTeams();
        if (players.Count < config.MinPlayers) return $"This vote needs {config.MinPlayers} players on the teams.";
        return TeamScramble.CanMix(players) ? null : NoOtherSplit;
    }

    private static bool TryGetVote(Kind kind, out VoteState vote)
    {
        foreach (var running in VoteRegistry.Votes)
        {
            if (running.Name != kind.Name) continue;
            vote = running;
            return true;
        }
        vote = default;
        return false;
    }

    // ---------------------------------------------------------------- the scramble

    private static void Decide(Kind kind)
    {
        waiting = kind;
        goalies = TeamScramble.Goalies();
        saidWhen = false;
    }

    private static void CarryOutWhenPossible()
    {
        var gm = GameCompat.GameManager;
        if (gm == null || gm.Phase == GamePhase.None) return;

        string when = waiting.StartsGame ? null : WhatToWaitFor(gm);
        if (when != null)
        {
            if (!saidWhen) Announce("Scramble", "The teams change " + when);
            saidWhen = true;
            return;
        }

        var kind = waiting;
        waiting = null;
        CarryOut(kind, gm);
    }

    private static string WhatToWaitFor(GameManager gm)
    {
        if (gm.Phase == GamePhase.BlueScore || gm.Phase == GamePhase.RedScore) return "after this goal";
        if (gm.Phase == GamePhase.GameOver || gm.Phase == GamePhase.PostGame || ShootoutRuns) return "when the next game starts";

        // In a pause nobody gets to their new place: a faceoff needs the clock, and frozen players who respawn are
        // put back where they stood. A warmup without a clock is no pause, that is how admins make one last.
        if (!gm.IsTicking && (gm.Phase != GamePhase.Warmup || PlayerMutePlugin.FrozenPlayers.Count > 0)) return "when the game resumes";
        return null;
    }

    private static void CarryOut(Kind kind, GameManager gm)
    {
        int players = TeamScramble.PlayersOnTeams().Count;
        var votes = GameCompat.VoteManager;

        // It is one team's vote, and the players who stay behind on that team could be few enough for the ballots
        // already cast to pass it
        votes.Server_CancelVotes("forfeit");

        var moves = TeamScramble.Mix(kind.StartsGame, goalies);
        if (kind.StartsGame)
        {
            // Both ask for something that has now happened
            votes.Server_CancelVotes("start");
            votes.Server_CancelVotes(Scramble.Name);

            // A game that starts during a pause would stand still
            if (!gm.IsTicking) VoteCommands.ResumeGame(gm);
            GameCompat.StartGame();
        }
        else if (moves.Count > 0) PutBackOnIce(moves, gm);

        if (moves.Count > 0) coolUntil = Time.realtimeSinceStartup + config.CooldownSeconds;
        string starting = kind.StartsGame ? ". The game is starting" : "";
        if (moves.Count > 0) Announce("Teams scrambled", $"{moves.Count} of {players} players changed sides" + starting);
        else Announce("Teams unchanged", "These players can't be split into different ones" + starting);
        foreach (var move in moves) TellNewTeam(move);
        Debug.Log($"[MuteMod] {kind.Title}: {moves.Count} of {players} players changed sides ({gm.Phase}).");
    }

    private static void PutBackOnIce(List<TeamScramble.Move> moves, GameManager gm)
    {
        int faceoffTick = ChatServerPatch.GetPhaseDurationTick(GamePhase.FaceOff, 4);
        switch (gm.Phase)
        {
            // Everybody skates on in the warmup. Whoever changed sides starts over on theirs.
            case GamePhase.Warmup:
                foreach (var move in moves)
                {
                    if (move.Position == null || move.Player.Phase != PlayerPhase.Play) continue;
                    var spot = move.Position.transform;
                    move.Player.Server_SpawnCharacter(spot.position, spot.rotation, move.Player.Role);
                }
                break;

            // Nobody can play on with the puck at the feet of a teammate who just became an opponent, so play
            // continues with a faceoff and the time that was left
            case GamePhase.Play:
                if (GameCompat.SetTickAfterFaceoff(gm.Tick)) gm.Server_SetGameState(GamePhase.FaceOff, faceoffTick);
                break;

            // The players who moved have only just been put in their new places
            case GamePhase.FaceOff:
                gm.Server_SetGameState(null, faceoffTick);
                break;
        }
    }

    private static void TellNewTeam(TeamScramble.Move move)
    {
        string team = PlayerUtils.WrapInTeamColor(move.Player.Team.ToString(), move.Player.Team);
        string place = move.Position != null ? ", at " + PlaceName(move.Position.Name) + "." : ". Choose a position.";
        Tell(move.Player, "You are on the " + team + " team now" + place);
    }

    private static string PlaceName(string position)
    {
        switch (position)
        {
            case "C": return "center";
            case "LW": return "left wing";
            case "RW": return "right wing";
            case "LD": return "left defense";
            case "RD": return "right defense";
            default: return position;
        }
    }

    // ---------------------------------------------------------------- the shootout mod

    private static Func<bool> shootoutRuns;

    // It is a mod of its own, which a server may or may not have
    private static bool ShootoutRuns
    {
        get
        {
            if (shootoutRuns == null)
            {
                var type = AccessTools.TypeByName("PoncePuck.Shootout.ShootoutController");
                var isActive = type != null ? AccessTools.PropertyGetter(type, "IsActive") : null;
                if (isActive != null && isActive.IsStatic) shootoutRuns = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), isActive);
                else shootoutRuns = () => false;
            }
            return shootoutRuns();
        }
    }

    // ---------------------------------------------------------------- chat

    private static void Announce(string what, string details)
    {
        ChatServerPatch.BroadcastSystem(GameCompat.ChatManager, ORANGE + B + what + EB + EC + WHITE + " - " + details + EC);
    }

    private static void AnnounceAdmin(string what)
    {
        ChatServerPatch.BroadcastSystem(GameCompat.ChatManager, ORANGE + B + "ADMIN" + EB + EC + WHITE + " has " + what + EC);
    }

    private static void Tell(Player player, string text)
    {
        ChatServerPatch.SendPrivate(GameCompat.ChatManager, player.OwnerClientId, WHITE + text + EC);
    }
}
