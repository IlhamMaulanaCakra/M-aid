using System.Text.Json.Serialization;

namespace MaidDesktop.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MaidMood
{
    Idle,
    Happy,
    Teasing,
    Strict,
    Thinking,
    Sleepy
}

public sealed class PersonalityTraits
{
    public int Playfulness { get; set; } = 70;
    public int Strictness { get; set; } = 55;
    public int Warmth { get; set; } = 75;
}

public sealed class MemoryItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Category { get; set; } = "about_me"; // about_me | personality_rule | inside_joke | reflection
    public string Content { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class TaskItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Title { get; set; } = string.Empty;
    public bool Done { get; set; }
}

public sealed class ProjectItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public List<TaskItem> Tasks { get; set; } = [];
}

public sealed class ParkedIdea
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Title { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public DateTime ParkedAt { get; set; } = DateTime.UtcNow;
}

public sealed class ChatTurn
{
    public string Role { get; set; } = "user"; // user | model
    public string Text { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public sealed class SelfLearningProfile
{
    /// <summary>Observed active ticks (4s each) per process name so M'aid learns Master's real routines locally.</summary>
    public Dictionary<string, int> AppTicks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Implicit engagement score (-3..+5) per process: rises when Master replies to her, softens if ignored.</summary>
    public Dictionary<string, int> AppEngagement { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Observed active ticks by hour of day (0..23) to learn sleep/coding rhythm naturally.</summary>
    public Dictionary<int, int> HourActivity { get; set; } = [];

    /// <summary>Tracks which auto-synthesized habit insights were already promoted to Memories.</summary>
    public List<string> PromotedHabitKeys { get; set; } = [];
}

public sealed class MaidDesktopState
{
    public string UserName { get; set; } = "Master";
    public string ApiKey { get; set; } = string.Empty;
    public string ModelId { get; set; } = "gemini-3.5-flash-lite";

    // Screen & audio awareness controls
    public bool AutoHideOnDeactivate { get; set; } = true;
    public bool ActiveWindowWatcherEnabled { get; set; } = true;
    public bool PeriodicVisionEnabled { get; set; } = true;
    public int PeriodicVisionSeconds { get; set; } = 30;
    public bool DesktopAudioEnabled { get; set; } = true;
    public bool PrivacyShieldEnabled { get; set; } = true;

    // Companion emotional, bond & autonomous self-learning state
    public int BondXp { get; set; } = 10;
    public int InteractionsCount { get; set; } = 0;
    public int TurnsSinceLastReflection { get; set; } = 0;
    public string LastUserVibe { get; set; } = "chill";
    public PersonalityTraits Personality { get; set; } = new();
    public SelfLearningProfile Learning { get; set; } = new();

    // Sidebar dock preference ("Right" | "Left")
    public string DockSide { get; set; } = "Right";
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }

    // Personal organizer & memory
    public List<ProjectItem> Projects { get; set; } = [];
    public List<ParkedIdea> Ideas { get; set; } = [];
    public List<MemoryItem> Memories { get; set; } = [];
    public List<ChatTurn> RecentHistory { get; set; } = [];
}
