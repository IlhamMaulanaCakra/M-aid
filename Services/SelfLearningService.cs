using MaidDesktop.Models;

namespace MaidDesktop.Services;

/// <summary>
/// Autonomous 3-layer self-learning engine:
/// 1) Zero-token ambient habit observation (favorite apps & active hours)
/// 2) Implicit engagement feedback (adapts chattiness per app based on whether Master replies)
/// 3) Clean natural context builder for Gemini so M'aid feels genuinely familiar over time.
/// </summary>
public static class SelfLearningService
{
    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "MaidDesktop", "explorer", "SearchHost", "ShellExperienceHost",
        "StartMenuExperienceHost", "LockApp", "ApplicationFrameHost", "dwm"
    };

    /// <summary>Called every ~4s by the local watcher (zero API tokens).</summary>
    public static void RecordAmbientTick(MaidDesktopState state, ActiveWindowInfo active)
    {
        var proc = (active.ProcessName ?? "").Trim();
        if (IgnoredProcesses.Contains(proc)) return;

        state.Learning.AppTicks[proc] = state.Learning.AppTicks.GetValueOrDefault(proc) + 1;
        var hour = DateTime.Now.Hour;
        state.Learning.HourActivity[hour] = state.Learning.HourActivity.GetValueOrDefault(hour) + 1;

        // Auto-promote genuine recurring habits into M'aid's Memory Journal once clear (~25 min observed)
        int ticks = state.Learning.AppTicks[proc];
        if (ticks >= 375) // 375 * 4s = 25 minutes
        {
            var habitKey = $"app:{proc.ToLowerInvariant()}";
            if (!state.Learning.PromotedHabitKeys.Contains(habitKey))
            {
                state.Learning.PromotedHabitKeys.Add(habitKey);
                StateRepository.AddUniqueMemory(
                    state,
                    "about_me",
                    $"{state.UserName} regularly spends focused time in {proc}."
                );
            }
        }

        // Detect genuine night-owl habit (~30 min active between 00:00 and 04:00)
        int lateNightTicks = Enumerable.Range(0, 5).Sum(h => state.Learning.HourActivity.GetValueOrDefault(h));
        if (lateNightTicks >= 450 && !state.Learning.PromotedHabitKeys.Contains("habit:night_owl"))
        {
            state.Learning.PromotedHabitKeys.Add("habit:night_owl");
            StateRepository.AddUniqueMemory(
                state,
                "about_me",
                $"{state.UserName} tends to be a night owl who stays active past midnight."
            );
        }
    }

    /// <summary>
    /// Implicit feedback: if Master replies to M'aid while using an app, she learns they enjoy
    /// chatting there (+1). If Master repeatedly ignores her peek toasts on an app, she softens (-1).
    /// </summary>
    public static void RecordEngagement(MaidDesktopState state, string? processName, bool engaged)
    {
        var proc = (processName ?? "").Trim();
        if (IgnoredProcesses.Contains(proc)) return;

        var curr = state.Learning.AppEngagement.GetValueOrDefault(proc);
        var next = engaged ? Math.Min(5, curr + 1) : Math.Max(-3, curr - 1);
        state.Learning.AppEngagement[proc] = next;
    }

    /// <summary>
    /// Checks whether M'aid should chime in on this tick based on learned implicit preferences.
    /// Even if Master usually ignores an app (-3), she still speaks occasionally (~35%) so she stays alive.
    /// </summary>
    public static bool ShouldSpeakForApp(MaidDesktopState state, string? processName)
    {
        var proc = (processName ?? "").Trim();
        if (IgnoredProcesses.Contains(proc)) return true;

        var score = state.Learning.AppEngagement.GetValueOrDefault(proc);
        if (score >= 0) return true;
        if (score == -1) return Random.Shared.NextDouble() < 0.75;
        if (score == -2) return Random.Shared.NextDouble() < 0.55;
        return Random.Shared.NextDouble() < 0.35;
    }

    /// <summary>Returns natural jitter around the configured interval so M'aid feels spontaneous, not robotic.</summary>
    public static int GetNaturalNextDelaySeconds(int baseSeconds, int backoffMultiplier)
    {
        var effective = Math.Clamp(baseSeconds * backoffMultiplier, 12, 300);
        // Keep maximum around baseSeconds when multiplier == 1: [base-6 .. base] for <= 30s
        if (backoffMultiplier == 1 && baseSeconds <= 35)
        {
            int minSec = Math.Max(12, baseSeconds - 7);
            return Random.Shared.Next(minSec, baseSeconds + 1);
        }
        int jitter = Math.Max(2, effective / 6);
        return Math.Clamp(effective + Random.Shared.Next(-jitter, jitter + 1), 12, 300);
    }

    public static string BuildLearnedHabitsSummary(MaidDesktopState state)
    {
        var topApps = state.Learning.AppTicks
            .OrderByDescending(kv => kv.Value)
            .Take(5)
            .Select(kv => $"{kv.Key} (~{Math.Max(1, kv.Value * 4 / 60)}m)")
            .ToList();

        var lovedApps = state.Learning.AppEngagement
            .Where(kv => kv.Value >= 2)
            .OrderByDescending(kv => kv.Value)
            .Take(4)
            .Select(kv => kv.Key)
            .ToList();

        var lines = new List<string>();
        if (topApps.Count > 0)
            lines.Add($"- Most-used apps you've noticed: {string.Join(", ", topApps)}");
        if (lovedApps.Count > 0)
            lines.Add($"- Apps where {state.UserName} enjoys chatting with you: {string.Join(", ", lovedApps)}");

        return lines.Count > 0
            ? string.Join("\n", lines)
            : "- Still observing Master's daily routines—pay attention and learn naturally!";
    }
}
