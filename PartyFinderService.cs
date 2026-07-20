using System;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace PartyFinderReup;

/// <summary>
/// Thin wrapper around the game's native Party Finder recruitment functions.
///
/// The relevant functions are not exposed by name in FFXIVClientStructs, so we
/// locate them with signature scanning. If a game patch shifts these functions
/// the signatures below may need updating (see README). Every feature degrades
/// gracefully and logs clearly when a signature cannot be resolved.
/// </summary>
public sealed unsafe class PartyFinderService : IDisposable
{
    // --- Signatures ---------------------------------------------------------
    // Each begins with 0xE8 (a relative CALL). Dalamud's ScanText resolves the
    // call target automatically, so these yield the actual function addresses.
    private const string StartRecruitingSig = "E8 ?? ?? ?? ?? 48 8B CD E8 ?? ?? ?? ?? 33 DB";
    private const string LeaveDutySig = "E8 ?? ?? ?? ?? 84 C0 0F 84 ?? ?? ?? ?? 41 83 8F";
    private const string GetActiveRecruiterContentIdSig = "E8 ?? ?? ?? ?? 48 85 C0 75 ?? F6 83";
    private const string IsLocalPlayerInPartySig = "E8 ?? ?? ?? ?? 84 C0 74 ?? E8 ?? ?? ?? ?? 84 C0 75 ?? 33 D2 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B C8";
    private const string IsLocalPlayerPartyLeaderSig = "E8 ?? ?? ?? ?? 84 C0 75 ?? 33 D2 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B C8";
    private const string UpdatePartyFinderListingsSig = "E8 ?? ?? ?? ?? EB ?? 8B 9E ?? ?? ?? ?? 48 8D 8D";

    // The LeaveDuty function takes a sub-object of the agent found at this offset.
    private const int LeaveDutyPointerOffset = 0x1C;

    private delegate long StartRecruitingDelegate(nint agent);
    private delegate void LeaveDutyDelegate(nint target, byte skipCrossRealmCheck);
    private delegate ulong GetActiveRecruiterContentIdDelegate(nint agent);
    private delegate byte IsLocalPlayerInPartyDelegate();
    private delegate byte IsLocalPlayerPartyLeaderDelegate();
    private delegate void UpdatePartyFinderListingsDelegate(nint agent, byte unknown, byte preserveSelection);

    private readonly IPluginLog log;

    private Hook<StartRecruitingDelegate>? startRecruitingHook;
    private LeaveDutyDelegate? leaveDuty;
    private GetActiveRecruiterContentIdDelegate? getActiveRecruiterContentId;
    private IsLocalPlayerInPartyDelegate? isLocalPlayerInParty;
    private IsLocalPlayerPartyLeaderDelegate? isLocalPlayerPartyLeader;
    private UpdatePartyFinderListingsDelegate? updatePartyFinderListings;

    private bool pluginInitiatedRecruit;

    /// <summary>
    /// Fired (on the framework thread) when recruitment successfully begins from
    /// the game UI, i.e. the player clicked "Recruit Members" themselves.
    /// </summary>
    public event Action? RecruitmentStartedByUser;

    /// <summary>True if the core functions needed to re-post were found.</summary>
    public bool CanReup => startRecruitingHook != null && leaveDuty != null;

    public PartyFinderService(ISigScanner sigScanner, IGameInteropProvider interop, IPluginLog log)
    {
        this.log = log;

        TryResolve("StartRecruiting", StartRecruitingSig, sigScanner, ptr =>
            startRecruitingHook = interop.HookFromAddress<StartRecruitingDelegate>(ptr, StartRecruitingDetour));

        TryResolve("LeaveDuty", LeaveDutySig, sigScanner, ptr =>
            leaveDuty = Marshal.GetDelegateForFunctionPointer<LeaveDutyDelegate>(ptr));

        TryResolve("GetActiveRecruiterContentId", GetActiveRecruiterContentIdSig, sigScanner, ptr =>
            getActiveRecruiterContentId = Marshal.GetDelegateForFunctionPointer<GetActiveRecruiterContentIdDelegate>(ptr));

        TryResolve("IsLocalPlayerInParty", IsLocalPlayerInPartySig, sigScanner, ptr =>
            isLocalPlayerInParty = Marshal.GetDelegateForFunctionPointer<IsLocalPlayerInPartyDelegate>(ptr));

        TryResolve("IsLocalPlayerPartyLeader", IsLocalPlayerPartyLeaderSig, sigScanner, ptr =>
            isLocalPlayerPartyLeader = Marshal.GetDelegateForFunctionPointer<IsLocalPlayerPartyLeaderDelegate>(ptr));

        TryResolve("UpdatePartyFinderListings", UpdatePartyFinderListingsSig, sigScanner, ptr =>
            updatePartyFinderListings = Marshal.GetDelegateForFunctionPointer<UpdatePartyFinderListingsDelegate>(ptr));

        startRecruitingHook?.Enable();
    }

    private void TryResolve(string name, string signature, ISigScanner scanner, Action<nint> onFound)
    {
        try
        {
            var ptr = scanner.ScanText(signature);
            onFound(ptr);
            log.Information($"Resolved {name} at 0x{ptr:X}.");
        }
        catch (Exception ex)
        {
            log.Error(ex, $"Failed to resolve signature for {name}. The related feature will be unavailable until the signature is updated.");
        }
    }

    private long StartRecruitingDetour(nint agent)
    {
        long result;
        var initiatedByPlugin = pluginInitiatedRecruit;
        try
        {
            result = startRecruitingHook!.Original(agent);
        }
        catch (Exception ex)
        {
            log.Error(ex, "Exception inside StartRecruiting; calling original.");
            return startRecruitingHook!.Original(agent);
        }

        if (result == 0 && !initiatedByPlugin)
        {
            try
            {
                RecruitmentStartedByUser?.Invoke();
            }
            catch (Exception ex)
            {
                log.Error(ex, "Error dispatching RecruitmentStartedByUser.");
            }
        }

        return result;
    }

    private static nint GetAgent() => (nint)AgentLookingForGroup.Instance();

    /// <summary>Content id of the party's active recruiter, or 0 if nobody is recruiting.</summary>
    public ulong GetActiveRecruiterContentId()
    {
        if (getActiveRecruiterContentId == null)
            return 0;

        var agent = GetAgent();
        if (agent == nint.Zero)
            return 0;

        try
        {
            return getActiveRecruiterContentId(agent);
        }
        catch (Exception ex)
        {
            log.Error(ex, "Error calling GetActiveRecruiterContentId.");
            return 0;
        }
    }

    public bool IsRecruiting() => GetActiveRecruiterContentId() != 0;

    public bool IsInParty()
    {
        try
        {
            return isLocalPlayerInParty != null && isLocalPlayerInParty() != 0;
        }
        catch (Exception ex)
        {
            log.Error(ex, "Error calling IsLocalPlayerInParty.");
            return false;
        }
    }

    public bool IsPartyLeader()
    {
        try
        {
            return isLocalPlayerPartyLeader != null && isLocalPlayerPartyLeader() != 0;
        }
        catch (Exception ex)
        {
            log.Error(ex, "Error calling IsLocalPlayerPartyLeader.");
            return false;
        }
    }

    /// <summary>
    /// Refreshes the agent's listing/slot data so it reflects the current party
    /// (e.g. members who have joined since recruitment started). Without this, a
    /// re-post can use stale slot data and fail to stay up. Optional: no-op if the
    /// signature could not be resolved. Must run on the framework thread.
    /// </summary>
    public bool RefreshListings()
    {
        if (updatePartyFinderListings == null)
            return false;

        var agent = GetAgent();
        if (agent == nint.Zero)
            return false;

        updatePartyFinderListings(agent, 1, 1);
        return true;
    }

    /// <summary>Takes the current listing down. Must run on the framework thread.</summary>
    public void LeaveCurrentListing()
    {
        if (leaveDuty == null)
            throw new InvalidOperationException("LeaveDuty function is unavailable.");

        var agent = GetAgent();
        if (agent == nint.Zero)
            throw new InvalidOperationException("LookingForGroup agent is null.");

        var target = Marshal.ReadIntPtr(agent + LeaveDutyPointerOffset);
        leaveDuty(target, 0);
    }

    /// <summary>Re-posts the listing using the stored recruitment settings. Must run on the framework thread.</summary>
    public long StartRecruiting()
    {
        if (startRecruitingHook == null)
            throw new InvalidOperationException("StartRecruiting function is unavailable.");

        var agent = GetAgent();
        if (agent == nint.Zero)
            throw new InvalidOperationException("LookingForGroup agent is null.");

        pluginInitiatedRecruit = true;
        try
        {
            return startRecruitingHook.Original(agent);
        }
        finally
        {
            pluginInitiatedRecruit = false;
        }
    }

    public string GetStoredComment()
    {
        var agent = (AgentLookingForGroup*)GetAgent();
        if (agent == null)
            return string.Empty;

        return agent->StoredRecruitmentInfo.CommentString ?? string.Empty;
    }

    public void SetStoredComment(string comment)
    {
        var agent = (AgentLookingForGroup*)GetAgent();
        if (agent == null)
            return;

        agent->StoredRecruitmentInfo.CommentString = comment;
    }

    public void Dispose()
    {
        startRecruitingHook?.Disable();
        startRecruitingHook?.Dispose();
        startRecruitingHook = null;
    }
}
