// TeamScramble.cs - Deals the players out over the two teams again
//
// Goalies stay. They keep their team and their net, everybody else can change sides.
//
// A shuffle is not enough. Dealing the players out at random hands back the same teams now and then, or the same
// teams with their colors swapped, and that is not what anybody voted for. So this counts how many old teammates
// every possible exchange would part, keeps the exchanges that come close to the best, and leaves only who exactly
// goes to chance.
//
// A team change is not a move. The game changes teams only through its menus, which let go of the player's position
// first. Left alone, a scrambled player keeps the position of the team they were on: their new team can end up with
// two centers, and they line up on the wrong side at the next faceoff. So everybody who moves is given the same
// position on the other side, or the closest one that is free there.

using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

public static class TeamScramble
{
    // Somebody who changed sides, and where they play now. No position means they have to choose one.
    public readonly struct Move
    {
        public readonly Player Player;
        public readonly PlayerPosition Position;
        public Move(Player player, PlayerPosition position) { Player = player; Position = position; }
    }

    // How many skaters each team gives up, and how many pairs of old teammates end up apart because of it
    private readonly struct Exchange
    {
        public readonly int FromBlue, FromRed, Parted;
        public Exchange(int fromBlue, int fromRed, int parted) { FromBlue = fromBlue; FromRed = fromRed; Parted = parted; }
    }

    private static readonly System.Random Chance = new System.Random();

    // True while players are being moved, when "X joined team Y" would come once for each of them
    private static bool moving;

    public static List<Player> PlayersOnTeams()
    {
        return PlayerRegistry.GetPlayers().Where(p => p && PlayerUtils.IsPlayingTeam(p.Team)).ToList();
    }

    // By their role, or by the position they hold: a goalie who is out of the net still counts. Nobody is one right
    // after a new game has begun, before the first position is chosen.
    public static List<Player> Goalies()
    {
        return PlayersOnTeams()
            .Where(p => p.Role == PlayerRole.Goalie || (p.PlayerPosition != null && p.PlayerPosition.Role == PlayerRole.Goalie)).ToList();
    }

    // Whether these players can be split into teams that differ from the ones they have
    public static bool CanMix(List<Player> players) => WorthwhileExchanges(players, Goalies()).Count > 0;

    // Changes the teams and returns everybody who ended up on the other one. Positions are left alone when a new game
    // follows at once, because that lets go of all of them anyway. alsoStay: whoever was in net when the scramble was
    // decided on.
    public static List<Move> Mix(bool newGameFollows, IEnumerable<Player> alsoStay)
    {
        var before = new Dictionary<Player, PlayerTeam>();
        foreach (var player in PickMovers(PlayersOnTeams(), Goalies().Union(alsoStay).ToList())) before[player] = player.Team;

        moving = true;
        try
        {
            // At once, not with the delay the game offers: that is a timer, and the player's next change of state
            // would call it off
            foreach (var change in before)
                change.Key.Server_SetGameState(null, PlayerUtils.GetOpposingTeam(change.Value));
        }
        finally { moving = false; }

        // Another mod can hold a player to their team, as Oom's Ruleset does with a penalty. So go by the team they
        // are on now, not by the one they were sent to.
        var moved = before.Keys.Where(p => p.Team != before[p]).ToList();
        if (newGameFollows) return moved.Select(p => new Move(p, null)).ToList();

        var seats = TakePositions(moved);
        return moved.Select(p => new Move(p, seats.TryGetValue(p, out var seat) ? seat : null)).ToList();
    }

    // ---------------------------------------------------------------- who goes

    private static List<Player> PickMovers(List<Player> players, List<Player> goalies)
    {
        var exchanges = WorthwhileExchanges(players, goalies);
        if (exchanges.Count == 0) return new List<Player>();

        var exchange = exchanges[Chance.Next(exchanges.Count)];
        var skaters = players.Except(goalies).ToList();
        var movers = PickSome(skaters.Where(p => p.Team == PlayerTeam.Blue), exchange.FromBlue);
        movers.AddRange(PickSome(skaters.Where(p => p.Team == PlayerTeam.Red), exchange.FromRed));
        return movers;
    }

    private static List<Player> PickSome(IEnumerable<Player> players, int count)
    {
        var pool = players.ToList();
        var picked = new List<Player>();
        for (int i = 0; i < count; i++)
        {
            int at = Chance.Next(pool.Count);
            picked.Add(pool[at]);
            pool.RemoveAt(at);
        }
        return picked;
    }

    private static List<Exchange> WorthwhileExchanges(List<Player> players, List<Player> goalies)
    {
        int blue = players.Count(p => p.Team == PlayerTeam.Blue), red = players.Count - blue;
        int blueGoalies = players.Count(p => p.Team == PlayerTeam.Blue && goalies.Contains(p));
        int redGoalies = players.Count(p => p.Team == PlayerTeam.Red && goalies.Contains(p));
        return WorthwhileExchanges(blue, red, blueGoalies, redGoalies);
    }

    // Every exchange that leaves the teams even and parts nearly as many teammates as possible. Nearly, so that it
    // isn't always the same number of players who go.
    private static List<Exchange> WorthwhileExchanges(int blue, int red, int blueGoalies, int redGoalies)
    {
        // How many players blue may have afterwards. With an odd number either team can have the extra one, unless
        // only one of them has a goalie: that team gets it, and both have as many skaters.
        int least = (blue + red) / 2, most = blue + red - least;
        if (blueGoalies > redGoalies) least = most;
        else if (redGoalies > blueGoalies) most = least;

        var all = new List<Exchange>();
        for (int size = least; size <= most; size++)
        {
            for (int fromBlue = 0; fromBlue <= blue - blueGoalies; fromBlue++)
            {
                int fromRed = size - blue + fromBlue;
                if (fromRed < 0 || fromRed > red - redGoalies) continue;
                all.Add(new Exchange(fromBlue, fromRed, fromBlue * (blue - fromBlue) + fromRed * (red - fromRed)));
            }
        }

        int best = all.Count > 0 ? all.Max(e => e.Parted) : 0;
        return all.Where(e => e.Parted > 0 && e.Parted * 5 >= best * 4).ToList();
    }

    // ---------------------------------------------------------------- where they play

    private static Dictionary<Player, PlayerPosition> TakePositions(List<Player> moved)
    {
        var held = moved.Where(p => p.PlayerPosition != null && p.PlayerPosition.Team != p.Team)
                        .ToDictionary(p => p, p => p.PlayerPosition);

        // All of them let go first, so that two who trade places find each other's free
        foreach (var position in held.Values) position.Server_Unclaim();

        // Nobody is put in net: the goalies did not move, so a free net was free before
        var free = PlayerRegistry.GetPlayerPositions()
            .Where(p => p && !p.IsClaimed && p.Role != PlayerRole.Goalie).ToList();

        var seats = new Dictionary<Player, PlayerPosition>();
        void Assign(Func<PlayerPosition, PlayerPosition, bool> fits)
        {
            foreach (var holder in held)
            {
                if (seats.ContainsKey(holder.Key)) continue;
                var seat = free.FirstOrDefault(p => p.Team == holder.Key.Team && fits(p, holder.Value));
                if (seat == null) continue;
                seats[holder.Key] = seat;
                free.Remove(seat);
            }
        }
        Assign((p, old) => p.Name == old.Name);
        Assign((p, old) => IsDefense(p) == IsDefense(old));
        Assign((p, old) => true);

        foreach (var player in held.Keys)
        {
            if (seats.TryGetValue(player, out var seat)) seat.Server_Claim(player);
            // Nothing free on the new team: back to the choice of positions, as when a player asks for it
            else player.Server_SetGameState(PlayerPhase.PositionSelect);
        }
        return seats;
    }

    private static bool IsDefense(PlayerPosition position) => position.Name.EndsWith("D");

    // One line says that the teams changed. Without this there would be another for every player, each with its own
    // sound.
    [HarmonyPatch(typeof(ChatManager), nameof(ChatManager.Server_BroadcastChatMessage), new[] { typeof(string), typeof(string) })]
    private static class NoJoinLineForEveryMove
    {
        private static bool Prefix() => !moving;
    }
}
