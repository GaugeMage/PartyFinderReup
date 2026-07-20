using System;
using Dalamud.Game;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace PartyFinderReup;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/pfreup";

    // How long (seconds) after we trigger a reup we avoid treating a momentary
    // "not recruiting" reading as the user having stopped. Covers the brief gap
    // while the listing is taken down and re-posted.
    private const int ReupGraceSeconds = 8;

    // Delay between taking the listing down and re-posting it.
    private const int RelistDelayMs = 1000;

    // After re-posting, how long to wait before checking the listing actually
    // came back up, and how many full attempts to make before giving up.
    private const int ReupVerifyDelayMs = 4000;
    private const int MaxReupAttempts = 2;

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;

    public Configuration Config { get; }

    private readonly PartyFinderService pf;
    private readonly FrameworkQueue queue;
    private readonly WindowSystem windowSystem = new("PartyFinderReup");
    private readonly ConfigWindow configWindow;

    private DateTime recruitStartedUtc = DateTime.MinValue;
    private DateTime lastReupUtc = DateTime.MinValue;
    private DateTime lastCheckUtc = DateTime.MinValue;
    private bool reupInProgress;
    private int reupAttempt;

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        pf = new PartyFinderService(SigScanner, GameInterop, Log);
        queue = new FrameworkQueue(Framework, Log);

        configWindow = new ConfigWindow(this);
        windowSystem.AddWindow(configWindow);

        pf.RecruitmentStartedByUser += OnRecruitmentStarted;
        Framework.Update += OnFrameworkUpdate;

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleConfigUi;

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open settings. Also: /pfreup on | off | now | status",
        });

        if (!pf.CanReup)
            Log.Warning("Core recruitment functions were not found. Auto reup will not work until the signatures are updated.");
    }

    public bool CanReup => pf.CanReup;
    public DateTime RecruitStartedUtc => recruitStartedUtc;
    public DateTime LastReupUtc => lastReupUtc;
    public bool IsRecruiting => pf.IsRecruiting();

    public TimeSpan? TimeUntilNextReup
    {
        get
        {
            if (recruitStartedUtc == DateTime.MinValue)
                return null;
            var due = recruitStartedUtc.AddMinutes(Config.ReupIntervalMinutes);
            return due - DateTime.UtcNow;
        }
    }

    private void OnRecruitmentStarted()
    {
        recruitStartedUtc = DateTime.UtcNow;
        Log.Information($"Recruitment started; reup timer set for {Config.ReupIntervalMinutes} minute(s).");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if ((now - lastCheckUtc).TotalMilliseconds < 1000)
            return;
        lastCheckUtc = now;

        if (!Config.AutoReupEnabled || reupInProgress)
            return;

        if (!ClientState.IsLoggedIn)
        {
            recruitStartedUtc = DateTime.MinValue;
            return;
        }

        var recruiting = pf.IsRecruiting();
        if (!recruiting)
        {
            // Ignore a momentary gap right after we triggered a reup.
            if ((now - lastReupUtc).TotalSeconds > ReupGraceSeconds)
                recruitStartedUtc = DateTime.MinValue;
            return;
        }

        // Only act on recruitment we actually own: solo, or as the party leader.
        // (If you joined someone else's recruiting party, it isn't ours to reup.)
        if (pf.IsInParty() && !pf.IsPartyLeader())
            return;

        // Recruiting but we never saw it start (e.g. plugin loaded mid-listing):
        // anchor the timer now so we still renew going forward.
        if (recruitStartedUtc == DateTime.MinValue)
        {
            recruitStartedUtc = now;
            return;
        }

        if ((now - recruitStartedUtc).TotalMinutes >= Config.ReupIntervalMinutes)
            TriggerReup(automatic: true);
    }

    private void TriggerReup(bool automatic)
    {
        if (!pf.CanReup)
        {
            if (!automatic)
                Notify("Cannot reup: required game functions were not found (signatures may need updating).", error: true);
            return;
        }

        reupInProgress = true;
        lastReupUtc = DateTime.UtcNow;
        reupAttempt = 0;

        Log.Information($"Reup starting (automatic={automatic}; inParty={pf.IsInParty()}, leader={pf.IsPartyLeader()}, recruiterId=0x{pf.GetActiveRecruiterContentId():X}).");

        var savedComment = Config.PreserveComment ? pf.GetStoredComment() : null;
        RunReupSequence(savedComment);
    }

    // One take-down/re-post cycle followed by a verification step that retries if
    // the listing did not actually come back up (e.g. stale slot data after a
    // party member joined).
    private void RunReupSequence(string? savedComment)
    {
        reupAttempt++;
        var attempt = reupAttempt;

        // Step 1: sync listing data with the current party (members who joined, etc.).
        queue.Enqueue(() =>
        {
            try
            {
                if (!pf.RefreshListings())
                    Log.Debug("RefreshListings unavailable (signature not resolved); continuing without it.");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RefreshListings failed.");
            }
        });

        // Step 2: take the current listing down.
        queue.Enqueue(() =>
        {
            try
            {
                pf.LeaveCurrentListing();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to take the current listing down.");
            }
        }, 300);

        // Step 3: re-post using the stored settings.
        queue.Enqueue(() =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(savedComment) && string.IsNullOrWhiteSpace(pf.GetStoredComment()))
                    pf.SetStoredComment(savedComment);

                var result = pf.StartRecruiting();
                recruitStartedUtc = DateTime.UtcNow;
                lastReupUtc = recruitStartedUtc;
                Log.Information($"StartRecruiting returned {result} (attempt {attempt}).");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to re-post the listing.");
            }
        }, RelistDelayMs);

        // Step 4: verify the listing is actually active; retry once if not.
        queue.Enqueue(() =>
        {
            if (pf.IsRecruiting())
            {
                Log.Information("Reup verified: your listing is active again.");
                if (Config.ShowChatNotifications)
                    Notify("Party Finder listing renewed.");
                reupInProgress = false;
            }
            else if (attempt < MaxReupAttempts)
            {
                Log.Warning($"Reup did not hold after attempt {attempt}; listing not active. Retrying...");
                RunReupSequence(savedComment);
            }
            else
            {
                Log.Warning($"Reup failed after {attempt} attempt(s): listing not active. A manual re-list may be needed.");
                if (Config.ShowChatNotifications)
                    Notify("Tried to renew the listing but it didn't stay up. You may need to re-list manually (see /xllog).", error: true);
                reupInProgress = false;
            }
        }, RelistDelayMs + ReupVerifyDelayMs);
    }

    public void ManualReupNow()
    {
        if (!pf.IsRecruiting())
        {
            Notify("You are not currently recruiting, so there is nothing to reup.", error: true);
            return;
        }

        if (reupInProgress)
        {
            Notify("A reup is already in progress.", error: true);
            return;
        }

        Notify("Renewing your Party Finder listing now...");
        TriggerReup(automatic: false);
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "":
                ToggleConfigUi();
                break;
            case "on":
                Config.AutoReupEnabled = true;
                Config.Save();
                Notify("Auto reup enabled.");
                break;
            case "off":
                Config.AutoReupEnabled = false;
                Config.Save();
                Notify("Auto reup disabled.");
                break;
            case "now":
                ManualReupNow();
                break;
            case "status":
                PrintStatus();
                break;
            default:
                Notify("Unknown option. Use: /pfreup [on|off|now|status]", error: true);
                break;
        }
    }

    private void PrintStatus()
    {
        Notify($"Auto reup: {(Config.AutoReupEnabled ? "ON" : "OFF")} | Interval: {Config.ReupIntervalMinutes} min | Recruiting: {(pf.IsRecruiting() ? "yes" : "no")}");
        var remaining = TimeUntilNextReup;
        if (Config.AutoReupEnabled && remaining.HasValue && pf.IsRecruiting())
        {
            var mins = Math.Max(0, remaining.Value.TotalMinutes);
            Notify($"Next reup in ~{mins:0.0} min.");
        }
    }

    private void ToggleConfigUi() => configWindow.Toggle();

    private static void Notify(string message, bool error = false)
    {
        if (error)
            ChatGui.PrintError($"[PF Reup] {message}");
        else
            ChatGui.Print($"[PF Reup] {message}");
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        pf.RecruitmentStartedByUser -= OnRecruitmentStarted;

        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleConfigUi;
        windowSystem.RemoveAllWindows();

        CommandManager.RemoveHandler(CommandName);

        queue.Dispose();
        pf.Dispose();
    }
}
