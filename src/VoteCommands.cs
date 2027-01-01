// VoteCommands.cs - Vote command handlers
// Votes run through the game's VoteManager, so they appear in the in-game vote panel (the same one
// /vk, /vs and /vw use) and players can answer with the Vote Yes / Vote No keys as well as /y and /n.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

public static class VoteCommands
{
    private const string WHITE = ChatColors.WHITE;
    private const string ORANGE = ChatColors.ORANGE;
    private const string RED = ChatColors.RED;
    private const string BLUE = ChatColors.BLUE;
    private const string B = ChatColors.B, EB = ChatColors.EB, EC = ChatColors.EC;

    // Names of MuteMod's votes start with this, to tell them apart from the game's own votes (kick, start, ...)
    internal const string VOTE_NAME_PREFIX = "mm:";

    internal static readonly PlayerTeam[] PlayingTeams = { PlayerTeam.Blue, PlayerTeam.Red };

    public static bool IsVoteCommand(string cmd)
    {
        return cmd == "/votemute" || cmd == "/vm" ||
               cmd == "/votepause" || cmd == "/vp" ||
               cmd == "/voteresume" || cmd == "/vr" ||
               cmd == "/votefaceoff" || cmd == "/vf" ||
               cmd == "/votesetgoals" || cmd == "/vsg" ||
               cmd == "/votesettime" || cmd == "/vst" ||
               cmd == "/votesetstate" || cmd == "/vss" ||
               IsYes(cmd) || IsNo(cmd);
    }

    private static bool IsYes(string cmd) => cmd == "/y" || cmd == "/yes";
    private static bool IsNo(string cmd) => cmd == "/n" || cmd == "/no";

    private static void SendPrivate(ChatManager ui, ulong clientId, string msg)
    {
        ChatServerPatch.SendPrivate(ui, clientId, msg);
    }

    private static void Broadcast(ChatManager ui, string msg)
    {
        ChatServerPatch.BroadcastSystem(ui, msg);
    }

    private static IEnumerator RestoreTickAfterFaceoff(GameManager gm, GamePhase originalPhase, int originalTick)
    {
        // Wait for the faceoff phase to complete naturally (game uses its own faceoff timer)
        while (gm != null && gm.Phase == GamePhase.FaceOff)
        {
            yield return new WaitForSeconds(0.25f);
        }
        
        // Small delay to let the phase transition settle
        yield return new WaitForSeconds(0.1f);
        
        // A faceoff leads to Play. Anything else means a new game has begun meanwhile, so leave its clock alone.
        if (gm == null || gm.Phase != GamePhase.Play) yield break;

        // Restore the original game clock after the faceoff countdown completes.
        if (originalPhase != GamePhase.FaceOff)
            gm.Server_SetGameState(originalPhase, originalTick, null, null, null, null);
    }

    private static void FreezeAllPlayers(bool freeze)
    {
        var nm = NetworkManager.Singleton;
        if (nm == null) return;

        foreach (var cc in nm.ConnectedClientsList)
        {
            var p = cc.PlayerObject?.GetComponent<Player>();
            if (p == null) continue;
            
            ulong steamId = PlayerHelpers.GetSteamIdFromPlayer(p);
            var body = p.PlayerBody;
            if (body != null)
            {
                if (freeze)
                {
                    // Store frozen state before freezing
                    var rb = body.GetComponent<Rigidbody>();
                    if (rb != null)
                    {
                        var frozenState = new PlayerMutePlugin.FrozenState
                        {
                            Position = body.transform.position,
                            Rotation = body.transform.rotation,
                            LinearVelocity = rb.linearVelocity,
                            AngularVelocity = rb.angularVelocity,
                            Team = p.Team,
                            WasHoldingPosition = p.PlayerPosition != null
                        };
                        PlayerMutePlugin.FrozenPlayers[steamId] = frozenState;
                    }
                    body.Server_Freeze();
                }
                else
                {
                    // Restore velocity when unfreezing
                    if (PlayerMutePlugin.FrozenPlayers.TryGetValue(steamId, out var state))
                    {
                        body.Server_Unfreeze();
                        var rb = body.GetComponent<Rigidbody>();
                        if (rb != null)
                        {
                            rb.linearVelocity = state.LinearVelocity;
                            rb.angularVelocity = state.AngularVelocity;
                        }
                        PlayerMutePlugin.FrozenPlayers.Remove(steamId);
                    }
                    else
                    {
                        body.Server_Unfreeze();
                    }
                }
            }
        }
        
        // If unfreezing all, clear any remaining frozen states for players who may have left
        if (!freeze)
        {
            PlayerMutePlugin.FrozenPlayers.Clear();
        }
    }

    // Ends a pause: everyone and the puck go on with the speed they had, and the clock runs again
    internal static void ResumeGame(GameManager gm)
    {
        // B310: Server_Resume removed - unfreeze players/puck manually
        FreezeAllPlayers(false);

        // Resume the game timer
        gm.Server_StartTicking();

        // Unfreeze puck with velocity restoration
        var puck = UnityEngine.Object.FindAnyObjectByType<Puck>();
        if (puck != null)
        {
            GameCompat.UnfreezePuck(puck);
            if (PlayerMutePlugin.FrozenPuck != null)
            {
                var rb = puck.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.linearVelocity = PlayerMutePlugin.FrozenPuck.LinearVelocity;
                    rb.angularVelocity = PlayerMutePlugin.FrozenPuck.AngularVelocity;
                }
                PlayerMutePlugin.FrozenPuck = null;
            }
        }
    }

    public static bool HandleVoteCommand(ChatManager ui, Player player, ulong clientId, string cmd, string arg1, string arg2)
    {
        try
        {
            var nm = ui.NetworkManager;

            // /y and /n answer the oldest vote the player has not answered yet, like the Vote Yes / Vote No keys
            if (IsYes(cmd) || IsNo(cmd))
            {
                return CastPendingVote(ui, player, clientId, IsYes(cmd));
            }

            if (player.Team != PlayerTeam.Red && player.Team != PlayerTeam.Blue)
            {
                SendPrivate(ui, clientId, WHITE + "Only players on Red or Blue teams can vote." + EC);
                return false;
            }

            // /votemute
            if (cmd == "/votemute" || cmd == "/vm")
            {
                if (string.IsNullOrEmpty(arg1))
                {
                    SendPrivate(ui, clientId, WHITE + B + "Usage:" + EB + " /votemute <name|#num|steamId>" + EC);
                    return false;
                }

                if (!PlayerHelpers.ResolvePlayer(nm, arg1, out var target, out var targetClientId, out var targetSteam) || targetSteam == 0)
                {
                    SendPrivate(ui, clientId, WHITE + "Player not found." + EC);
                    return false;
                }

                if (PlayerMutePlugin.IsAdmin(targetSteam) || PlayerMutePlugin.IsMod(targetSteam))
                {
                    SendPrivate(ui, clientId, RED + "Cannot vote mute staff members." + EC);
                    return false;
                }

                string targetName = target != null && !string.IsNullOrEmpty(target.Username) ? target.Username : targetSteam.ToString();
                string shownTarget = target != null ? ColoredVoteName(target) : targetSteam.ToString();

                return CastOrStartVote(ui, player, clientId, new VoteProposal(
                    VOTE_NAME_PREFIX + "mute:" + targetSteam,
                    "Mute " + shownTarget,
                    "use /vm or /votemute",
                    "Mute " + shownTarget + " for 10 minutes?",
                    PlayingTeams,
                    () => {
                        PlayerMutePlugin.SetMutedTimed(targetSteam, DateTime.UtcNow.AddMinutes(10));
                        Broadcast(ui, ORANGE + B + "Vote Passed" + EB + EC + WHITE + " - " + targetName + " has been muted for 10 minutes" + EC);
                    },
                    targetSteam.ToString()));
            }

            // /votepause
            if (cmd == "/votepause" || cmd == "/vp")
            {
                return CastOrStartVote(ui, player, clientId, new VoteProposal(
                    VOTE_NAME_PREFIX + "pause",
                    "Pause",
                    "use /vp or /votepause",
                    "Pause the game?",
                    PlayingTeams,
                    () => {
                        var gm = GameCompat.GameManager;
                        if (gm != null)
                        {
                            // B310: Server_Pause removed - freeze players/puck manually
                            FreezeAllPlayers(true);
                            
                            // Stop the game timer
                            gm.Server_StopTicking();
                            
                            // Freeze puck with velocity storage
                            var puck = UnityEngine.Object.FindAnyObjectByType<Puck>();
                            if (puck != null)
                            {
                                var rb = puck.GetComponent<Rigidbody>();
                                if (rb != null)
                                {
                                    PlayerMutePlugin.FrozenPuck = new PlayerMutePlugin.FrozenState
                                    {
                                        Position = rb.position,
                                        Rotation = rb.rotation,
                                        LinearVelocity = rb.linearVelocity,
                                        AngularVelocity = rb.angularVelocity
                                    };
                                }
                                GameCompat.FreezePuck(puck);
                            }
                            Broadcast(ui, ORANGE + B + "Vote Passed" + EB + EC + WHITE + " - Game paused" + EC);
                        }
                    }));
            }

            // /voteresume
            if (cmd == "/voteresume" || cmd == "/vr")
            {
                return CastOrStartVote(ui, player, clientId, new VoteProposal(
                    VOTE_NAME_PREFIX + "resume",
                    "Resume",
                    "use /vr or /voteresume",
                    "Resume the game?",
                    PlayingTeams,
                    () => {
                        var gm = GameCompat.GameManager;
                        if (gm != null)
                        {
                            ResumeGame(gm);
                            Broadcast(ui, ORANGE + B + "Vote Passed" + EB + EC + WHITE + " - Game resumed" + EC);
                        }
                    }));
            }
            // /votefaceoff
            if (cmd == "/votefaceoff" || cmd == "/vf")
            {
                // Don't allow faceoff during goal/replay phases
                var gmCheck = GameCompat.GameManager;
                if (gmCheck != null)
                {
                    var currentPhase = gmCheck.Phase;
                    if (currentPhase == GamePhase.BlueScore || currentPhase == GamePhase.RedScore || currentPhase == GamePhase.Replay)
                    {
                        SendPrivate(ui, clientId, WHITE + "Cannot vote for a faceoff during this time." + EC);
                        return false;
                    }
                }

                return CastOrStartVote(ui, player, clientId, new VoteProposal(
                    VOTE_NAME_PREFIX + "faceoff",
                    "Faceoff",
                    "use /vf or /votefaceoff",
                    "Call a faceoff?",
                    PlayingTeams,
                    () => {
                        var gm = GameCompat.GameManager;
                        if (gm != null)
                        {
                            // Store current tick to restore after the faceoff timer completes
                            GamePhase originalPhase = gm.Phase;
                            int originalTick = gm.Tick;

                            // Unfreeze everything if currently paused
                            FreezeAllPlayers(false);
                            var puck = UnityEngine.Object.FindAnyObjectByType<Puck>();
                            if (puck != null)
                            {
                                GameCompat.UnfreezePuck(puck);
                                PlayerMutePlugin.FrozenPuck = null;
                            }

                            int faceoffTick = ChatServerPatch.GetPhaseDurationTick(GamePhase.FaceOff, 4);

                            // Set phase to FaceOff using the configured faceoff timer instead of the current period clock.
                            gm.Server_SetGameState(GamePhase.FaceOff, faceoffTick, null, null, null, null);

                            // After faceoff ends, restore the original period's remaining time
                            gm.StartCoroutine(RestoreTickAfterFaceoff(gm, originalPhase, originalTick));

                            Broadcast(ui, ORANGE + B + "Vote Passed" + EB + EC + WHITE + " - Faceoff called" + EC);
                        }
                    }));
            }
            // /votesetgoals
            if (cmd == "/votesetgoals" || cmd == "/vsg")
            {
                if (string.IsNullOrEmpty(arg1) || string.IsNullOrEmpty(arg2))
                {
                    SendPrivate(ui, clientId, WHITE + B + "Usage:" + EB + " /votesetgoals <blue|red> <amount>" + EC);
                    return false;
                }

                string team = arg1.ToLowerInvariant();
                if (!team.StartsWith("b") && !team.StartsWith("r"))
                {
                    SendPrivate(ui, clientId, WHITE + "Team must be 'blue' or 'red'." + EC);
                    return false;
                }

                if (!int.TryParse(arg2, out int goals) || goals < 0)
                {
                    SendPrivate(ui, clientId, WHITE + "Invalid goal amount." + EC);
                    return false;
                }

                bool isBlue = team.StartsWith("b");
                string teamName = isBlue ? "BLUE" : "RED";
                string teamColor = isBlue ? BLUE : RED;
                string shownTeam = PlayerUtils.WrapInTeamColor(teamName, isBlue ? PlayerTeam.Blue : PlayerTeam.Red);

                return CastOrStartVote(ui, player, clientId, new VoteProposal(
                    VOTE_NAME_PREFIX + "setgoals:" + teamName + ":" + goals,
                    "Set " + shownTeam + " goals to " + goals,
                    "use /vsg or /votesetgoals",
                    "Set " + shownTeam + " goals to " + goals + "?",
                    PlayingTeams,
                    () => {
                        var gm = GameCompat.GameManager;
                        if (gm != null)
                        {
                            if (isBlue)
                                gm.Server_SetGameState(null, null, null, new int?(goals), null, null);
                            else
                                gm.Server_SetGameState(null, null, null, null, new int?(goals), null);
                            
                            Broadcast(ui, ORANGE + B + "Vote Passed" + EB + EC + WHITE + " - " + teamColor + B + teamName + EB + EC + WHITE + " goals set to " + goals + EC);
                        }
                    }));
            }

            // /votesettime
            if (cmd == "/votesettime" || cmd == "/vst")
            {
                if (string.IsNullOrEmpty(arg1))
                {
                    SendPrivate(ui, clientId, WHITE + B + "Usage:" + EB + " /votesettime <seconds>" + EC);
                    return false;
                }

                if (!int.TryParse(arg1, out int seconds) || seconds < 0)
                {
                    SendPrivate(ui, clientId, WHITE + "Invalid time." + EC);
                    return false;
                }

                int minutes = seconds / 60;
                int secs = seconds % 60;
                string timeStr = minutes > 0 ? $"{minutes}m {secs}s" : $"{secs}s";
                return CastOrStartVote(ui, player, clientId, new VoteProposal(
                    VOTE_NAME_PREFIX + "settime:" + seconds,
                    "Set time to " + timeStr,
                    "use /vst or /votesettime",
                    "Set the time to " + timeStr + "?",
                    PlayingTeams,
                    () => {
                        var gm = GameCompat.GameManager;
                        if (gm != null)
                        {
                            gm.Server_SetGameState(null, new int?(seconds), null, null, null, null);
                            Broadcast(ui, ORANGE + B + "Vote Passed" + EB + EC + WHITE + " - Time set to " + timeStr + EC);
                        }
                    }));
            }

            // /votesetstate
            if (cmd == "/votesetstate" || cmd == "/vss")
            {
                if (string.IsNullOrEmpty(arg1))
                {
                    SendPrivate(ui, clientId, WHITE + B + "Usage:" + EB + " /votesetstate <period>" + EC);
                    return false;
                }

                if (!int.TryParse(arg1, out int period) || period < 0)
                {
                    SendPrivate(ui, clientId, WHITE + "Invalid period." + EC);
                    return false;
                }

                string periodStr;
                if (period == 1) periodStr = "1st period";
                else if (period == 2) periodStr = "2nd period";
                else if (period == 3) periodStr = "3rd period";
                else periodStr = $"Overtime {period - 3}";
                
                return CastOrStartVote(ui, player, clientId, new VoteProposal(
                    VOTE_NAME_PREFIX + "setstate:" + period,
                    "Set state to " + periodStr,
                    "use /vss or /votesetstate",
                    "Set the game to " + periodStr + "?",
                    PlayingTeams,
                    () => {
                        var gm = GameCompat.GameManager;
                        if (gm != null)
                        {
                            gm.Server_SetGameState(null, null, new int?(period), null, null, null);
                            Broadcast(ui, ORANGE + B + "Vote Passed" + EB + EC + WHITE + " - Game state set to " + periodStr + EC);
                        }
                    }));
            }

            return false;
        }
        catch (Exception e)
        {
            Debug.LogError($"[MuteMod] Error in HandleVoteCommand: {e}");
            SendPrivate(ui, clientId, RED + "An error occurred processing the vote command." + EC);
            return false;
        }
    }

    // Joins the running vote of the same name, or starts it. The game's VoteManager then counts the ballots,
    // times the vote out, announces start/progress/outcome in chat and runs the proposal's action if it passes.
    internal static bool CastOrStartVote(ChatManager ui, Player player, ulong clientId, VoteProposal proposal)
    {
        var voteManager = GameCompat.VoteManager;
        if (voteManager == null)
        {
            SendPrivate(ui, clientId, WHITE + "Voting is not available right now." + EC);
            return false;
        }

        VoteCastResult result;
        if (VoteRegistry.TryGetTeamVoteByName(proposal.Name, player.Team, out var runningVote))
        {
            result = voteManager.Server_CastVote(runningVote.Id, player, true);
        }
        else if (HasVotedInModVote(player))
        {
            SendPrivate(ui, clientId, WHITE + "You cannot start a new vote while a vote you took part in is still running." + EC);
            return false;
        }
        else
        {
            result = voteManager.Server_StartVote(player, proposal);
        }

        ReportCastResult(ui, clientId, result);
        return false;
    }

    // Answers the oldest running vote, ours or the game's, that the player can take part in and has not answered
    private static bool CastPendingVote(ChatManager ui, Player player, ulong clientId, bool inFavour)
    {
        var voteManager = GameCompat.VoteManager;
        if (voteManager != null && player != null)
        {
            string steamId = player.SteamId;
            var votes = VoteRegistry.Votes;
            for (int i = 0; i < votes.Count; i++)
            {
                int voteId = votes[i].Id;
                if (VoteRegistry.IsVoter(voteId, steamId) && !VoteRegistry.HasVoted(voteId, steamId))
                {
                    ReportCastResult(ui, clientId, voteManager.Server_CastVote(voteId, player, inFavour));
                    return false;
                }
            }
        }

        SendPrivate(ui, clientId, WHITE + "No active votes to vote on, or you've already voted." + EC);
        return false;
    }

    private static bool HasVotedInModVote(Player player)
    {
        var votes = VoteRegistry.Votes;
        for (int i = 0; i < votes.Count; i++)
        {
            if (votes[i].Name.ToString().StartsWith(VOTE_NAME_PREFIX, StringComparison.Ordinal) &&
                VoteRegistry.HasVoted(votes[i].Id, player.SteamId))
                return true;
        }
        return false;
    }

    internal static void ReportCastResult(ChatManager ui, ulong clientId, VoteCastResult result)
    {
        switch (result)
        {
            case VoteCastResult.Cast:
                break;
            case VoteCastResult.AlreadyVoted:
                SendPrivate(ui, clientId, WHITE + "You have already voted for this." + EC);
                break;
            case VoteCastResult.VoteNotFound:
                SendPrivate(ui, clientId, WHITE + "This vote has ended." + EC);
                break;
            default:
                SendPrivate(ui, clientId, WHITE + "You can't take part in this vote." + EC);
                break;
        }
    }

    // Vote text is replicated in fixed-size strings and the game refuses a vote whose text does not fit,
    // so cap the username at this many UTF-8 bytes
    private const int MAX_VOTE_NAME_BYTES = 32;

    // The player's name in their team color, as a player tag: clients show it as "#number name",
    // or as an alias when they hide other players' identities
    private static string ColoredVoteName(Player p)
    {
        string name = p.Username ?? string.Empty;
        while (name.Length > 0 &&
               (Encoding.UTF8.GetByteCount(name) > MAX_VOTE_NAME_BYTES || char.IsHighSurrogate(name[name.Length - 1])))
        {
            name = name.Substring(0, name.Length - 1);
        }
        return PlayerUtils.WrapInTeamColor($"<player={p.SteamId}:{p.Number}>{name}</player>", p.Team);
    }
}
