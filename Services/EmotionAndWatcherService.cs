using System.Text.RegularExpressions;
using MaidDesktop.Models;

namespace MaidDesktop.Services;

public sealed record BondInfo(int Level, string Title, int ProgressPct);
public sealed record WatcherReaction(MaidMood Mood, string Line, string Category);
public sealed record LocalReflexResult(
    MaidMood Mood,
    string Reply,
    int? StartTimerMinutes = null,
    (string Title, string Notes)? ParkIdea = null,
    (string Category, string Content)? SaveMemory = null
);

public static class EmotionAndWatcherService
{
    private static readonly Regex CodingRegex = new(
        @"(visual studio|code\.exe|\bcode\b|vscode|unity|godot|netbeans|rider|intellij|pycharm|android studio|antigravity|github|terminal|powershell|cmd|wt\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex GamingRegex = new(
        @"(touhou|th0[6-9]|th1[0-9]|danmaku|rhythm|melatonin|osu!|steam|itch\.io|project zomboid|holocure|minecraft|valorant|genshin|honkai)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex DistractionRegex = new(
        @"(youtube|reddit|tiktok|twitch|x\.com|twitter|instagram|facebook|netflix|shorts|bilibili)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex TiredRegex = new(
        @"\b(tired|exhausted|sleepy|burnout|burned out|drained|capek|lelah|ngantuk|no energy)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex StressedRegex = new(
        @"\b(stressed|anxious|overwhelmed|stuck|frustrated|broken|confused|pusing|bingung|giving up)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex HypedRegex = new(
        @"\b(shipped|finished|done|works|yay|awesome|excited|published|fixed it|passed|mantap)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    public static BondInfo GetBondInfo(int xp)
    {
        return xp switch
        {
            >= 500 => new BondInfo(5, "Head Maid of the Screen", 100),
            >= 280 => new BondInfo(4, "Co-Dev Partner", Math.Min(100, (xp - 280) * 100 / 220)),
            >= 140 => new BondInfo(3, "Trusted Confidante", Math.Min(100, (xp - 140) * 100 / 140)),
            >= 50 => new BondInfo(2, "Attentive Maid", Math.Min(100, (xp - 50) * 100 / 90)),
            _ => new BondInfo(1, "Newly Awakened", Math.Min(100, Math.Max(0, xp) * 100 / 50))
        };
    }

    public static string DetectUserVibe(string text)
    {
        if (TiredRegex.IsMatch(text)) return "tired";
        if (StressedRegex.IsMatch(text)) return "stressed";
        if (HypedRegex.IsMatch(text)) return "hyped";
        return "chill";
    }

    public static MaidMood GetTimeAwareDefaultMood()
    {
        var hour = DateTime.Now.Hour;
        return hour switch
        {
            >= 5 and < 11 => MaidMood.Happy,
            >= 11 and < 17 => MaidMood.Idle,
            >= 17 and < 22 => MaidMood.Teasing,
            _ => MaidMood.Sleepy
        };
    }

    public static (MaidMood Mood, string Line) GetTapReaction(MaidDesktopState state)
    {
        var hour = DateTime.Now.Hour;
        var name = state.UserName;
        if (hour >= 23 || hour < 5)
        {
            return (MaidMood.Sleepy, $"Mhm...? Still awake, {name}? Hit Alt+M if you want me to check your screen, or let's wrap up and get some sleep soon~");
        }
        if (state.Personality.Playfulness >= 65)
        {
            return (MaidMood.Teasing, $"Poking me on your desktop, {name}? Hehe—click 👁 (or press Alt+M) if you want me to peek at what you're doing!");
        }
        return (MaidMood.Happy, $"Right here beside you, {name}! Click Chat or press Alt+M anytime you want company.");
    }

    /// <summary>
    /// Zero-token active-window watcher: checks window title & process name locally
    /// to react to coding, gaming, or focus distractions without calling Gemini.
    /// </summary>
    public static WatcherReaction? EvaluateWindowChange(
        ActiveWindowInfo info,
        string lastCategory,
        bool focusTimerRunning,
        MaidDesktopState state)
    {
        if (string.IsNullOrWhiteSpace(info.Title) && string.IsNullOrWhiteSpace(info.ProcessName))
            return null;

        if (info.ProcessName.Equals("MaidDesktop", StringComparison.OrdinalIgnoreCase))
            return null;

        var combined = $"{info.ProcessName} {info.Title}";
        string category =
            DistractionRegex.IsMatch(combined) ? "distraction" :
            GamingRegex.IsMatch(combined) ? "gaming" :
            CodingRegex.IsMatch(combined) ? "coding" :
            "other";

        if (category == "other" || category == lastCategory)
            return null;

        var name = state.UserName;
        var isLate = DateTime.Now.Hour >= 23 || DateTime.Now.Hour < 5;

        if (category == "distraction")
        {
            if (focusTimerRunning)
            {
                return new WatcherReaction(
                    MaidMood.Strict,
                    $"Ahem, {name}! Isn't your Focus Timer running right now? Close that tab before I lock your mouse~",
                    category
                );
            }
            if (state.Personality.Playfulness >= 55)
            {
                return new WatcherReaction(
                    MaidMood.Teasing,
                    $"Taking a little video break, {name}? Fair enough—just don't let 5 minutes turn into 2 hours!",
                    category
                );
            }
            return null;
        }

        if (category == "gaming")
        {
            return new WatcherReaction(
                MaidMood.Happy,
                $"Game time, {name}! Have fun—and press Alt+G anytime if you want me in click-through Ghost Mode so I don't block your dodges!",
                category
            );
        }

        if (category == "coding")
        {
            return isLate
                ? new WatcherReaction(
                    MaidMood.Sleepy,
                    $"Late-night coding session, {name}? I'm right here—press Alt+M if a bug fights you, and hydrate!",
                    category)
                : new WatcherReaction(
                    MaidMood.Idle,
                    $"Back in dev mode, {name}! Let's ship one clean improvement today. Press Alt+M if you want me to read your screen.",
                    category);
        }

        return null;
    }

    public static LocalReflexResult? MatchLocalReflex(string rawInput, string userName)
    {
        var text = rawInput.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 160) return null;

        var timerMatch = Regex.Match(
            text,
            @"^(?:start|set|focus|timer)\s+(?:a\s+)?(\d{1,3})\s*(?:m|min|mins|minutes?)?(?:\s+(?:focus|timer|work|game|study))?[!.]*$",
            RegexOptions.IgnoreCase
        );
        if (timerMatch.Success && int.TryParse(timerMatch.Groups[1].Value, out var mins))
        {
            mins = Math.Clamp(mins, 1, 120);
            return new LocalReflexResult(
                MaidMood.Happy,
                $"Focus timer started for {mins}m, {userName}! (Zero-Token Reflex — I'll watch for distractions!)",
                StartTimerMinutes: mins
            );
        }

        var parkMatch = Regex.Match(text, @"^park(?:\s+idea)?\s*[:\-]\s*(.+)$", RegexOptions.IgnoreCase);
        if (parkMatch.Success)
        {
            var payload = parkMatch.Groups[1].Value.Trim();
            var parts = payload.Split([" - ", " — "], 2, StringSplitOptions.TrimEntries);
            var title = parts[0];
            var notes = parts.Length > 1 ? parts[1] : "Parked from desktop bubble so we stay on track.";
            return new LocalReflexResult(
                MaidMood.Teasing,
                $"Another shiny idea caught, {userName}! Parked \"{title}\" safely in your Vault offline.",
                ParkIdea: (title, notes)
            );
        }

        var teachMatch = Regex.Match(text, @"^(teach|rule|remember)\s*[:\-]\s*(.+)$", RegexOptions.IgnoreCase);
        if (teachMatch.Success)
        {
            var kind = teachMatch.Groups[1].Value.ToLowerInvariant();
            var content = teachMatch.Groups[2].Value.Trim();
            var cat = kind == "remember" ? "about_me" : "personality_rule";
            return new LocalReflexResult(
                MaidMood.Happy,
                $"Saved to my Memory Journal, {userName}! I'll remember: \"{content}\"",
                SaveMemory: (cat, content)
            );
        }

        return null;
    }
}
