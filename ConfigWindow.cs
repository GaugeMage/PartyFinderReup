using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace PartyFinderReup;

public sealed class ConfigWindow : Window
{
    private readonly Plugin plugin;

    private Configuration Config => plugin.Config;

    public ConfigWindow(Plugin plugin)
        : base("Party Finder Reup###PartyFinderReupConfig")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(380, 260),
            MaximumSize = new Vector2(700, 600),
        };
    }

    public override void Draw()
    {
        if (!plugin.CanReup)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.4f, 0.4f, 1f));
            ImGui.TextWrapped("The game functions needed to re-post listings could not be found. This usually means a game update changed them and the plugin's signatures need updating. Auto reup is disabled until then.");
            ImGui.PopStyleColor();
            ImGui.Separator();
        }

        var enabled = Config.AutoReupEnabled;
        if (ImGui.Checkbox("Enable auto reup", ref enabled))
        {
            Config.AutoReupEnabled = enabled;
            Config.Save();
        }
        HelpMarker("While recruiting, automatically re-post your Party Finder listing on the interval below so it never drops off the board.");

        ImGui.Spacing();

        var interval = Config.ReupIntervalMinutes;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderInt("Renew every (minutes)", ref interval, 1, 60))
        {
            Config.ReupIntervalMinutes = Math.Clamp(interval, 1, 60);
            Config.Save();
        }
        HelpMarker("Party Finder listings expire after 60 minutes. A value slightly below 60 (the default is 55) renews the listing just before it expires so there is no visible gap.");

        var preserve = Config.PreserveComment;
        if (ImGui.Checkbox("Preserve recruitment comment", ref preserve))
        {
            Config.PreserveComment = preserve;
            Config.Save();
        }
        HelpMarker("Re-apply your listing description if the game clears it during a renewal.");

        var notify = Config.ShowChatNotifications;
        if (ImGui.Checkbox("Show chat notifications", ref notify))
        {
            Config.ShowChatNotifications = notify;
            Config.Save();
        }

        ImGui.Separator();
        DrawStatus();

        ImGui.Separator();
        ImGui.BeginDisabled(!plugin.IsRecruiting);
        if (ImGui.Button("Reup now"))
            plugin.ManualReupNow();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled("(or type /pfreup now)");
    }

    private void DrawStatus()
    {
        ImGui.TextUnformatted("Status");
        ImGui.Indent();

        var recruiting = plugin.IsRecruiting;
        ImGui.TextUnformatted("Currently recruiting: ");
        ImGui.SameLine();
        if (recruiting)
            ImGui.TextColored(new Vector4(0.4f, 1f, 0.4f, 1f), "yes");
        else
            ImGui.TextDisabled("no");

        if (Config.AutoReupEnabled && recruiting)
        {
            var remaining = plugin.TimeUntilNextReup;
            if (remaining.HasValue)
            {
                var mins = Math.Max(0, remaining.Value.TotalMinutes);
                ImGui.TextUnformatted($"Next reup in ~{mins:0.0} min");
            }
        }

        if (plugin.LastReupUtc != DateTime.MinValue)
        {
            var ago = DateTime.UtcNow - plugin.LastReupUtc;
            ImGui.TextDisabled($"Last reup: {FormatAgo(ago)} ago");
        }

        ImGui.Unindent();
    }

    private static string FormatAgo(TimeSpan span)
    {
        if (span.TotalMinutes < 1)
            return $"{span.TotalSeconds:0}s";
        if (span.TotalHours < 1)
            return $"{span.TotalMinutes:0}m";
        return $"{span.TotalHours:0.0}h";
    }

    private static void HelpMarker(string text)
    {
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 24f);
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
    }
}
