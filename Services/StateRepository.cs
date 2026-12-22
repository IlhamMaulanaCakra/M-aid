using System.IO;
using System.Text.Json;
using MaidDesktop.Models;

namespace MaidDesktop.Services;

public static class StateRepository
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string StateDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MaidDesktop");

    public static string StateFilePath => Path.Combine(StateDirectory, "state.json");

    public static MaidDesktopState CreateDefault()
    {
        return new MaidDesktopState
        {
            Projects =
            [
                new ProjectItem
                {
                    Id = "proj-visualizer",
                    Name = "Audio Visualizer",
                    Role = "SE + Mobile Flagship",
                    Tasks =
                    [
                        new TaskItem { Title = "Polish web UI & refactor audio sync modules" },
                        new TaskItem { Title = "Audit mobile export performance" }
                    ]
                },
                new ProjectItem
                {
                    Id = "proj-danmaku",
                    Name = "Rhythm Danmaku",
                    Role = "Shipped on Itch.io",
                    Tasks =
                    [
                        new TaskItem { Title = "Record 25s gameplay trailer & GIF for marketing push" }
                    ]
                },
                new ProjectItem
                {
                    Id = "proj-kaela",
                    Name = "Kaela Rhythm Fan Game",
                    Role = "Team & Community Project",
                    Tasks =
                    [
                        new TaskItem { Title = "Build 1-song vertical slice with placeholder art" },
                        new TaskItem { Title = "Write asset spec to recruit an artist" }
                    ]
                }
            ],
            Ideas =
            [
                new ParkedIdea
                {
                    Title = "Project Zomboid Extraction Game",
                    Notes = "Parked until graduation portfolio & 3 flagship projects are solid."
                },
                new ParkedIdea
                {
                    Title = "Dungeon Crawler RPG",
                    Notes = "Save for post-graduation game jam."
                }
            ],
            Memories =
            [
                new MemoryItem
                {
                    Category = "about_me",
                    Content = "Graduating from university soon — building Software Engineer skills while pursuing Game Dev."
                },
                new MemoryItem
                {
                    Category = "about_me",
                    Content = "Loves rhythm games, bullet hell (Touhou/danmaku), audio visualizers, and VTuber fan games."
                },
                new MemoryItem
                {
                    Category = "personality_rule",
                    Content = "When Master sounds tired or stressed, drop strict teasing and switch to cozy gentle care."
                }
            ]
        };
    }

    public static MaidDesktopState Load()
    {
        try
        {
            if (!File.Exists(StateFilePath))
            {
                var created = CreateDefault();
                Save(created);
                return created;
            }

            var json = File.ReadAllText(StateFilePath);
            var loaded = JsonSerializer.Deserialize<MaidDesktopState>(json, JsonOpts);
            if (loaded is null) return CreateDefault();

            if (string.IsNullOrWhiteSpace(loaded.ModelId) || loaded.ModelId.StartsWith("gemini-2.5", StringComparison.OrdinalIgnoreCase))
            {
                loaded.ModelId = "gemini-3.5-flash-lite";
            }
            if (loaded.PeriodicVisionSeconds < 10 || loaded.PeriodicVisionSeconds > 600)
            {
                loaded.PeriodicVisionSeconds = 30;
            }
            if (loaded.Projects.Count == 0)
            {
                loaded.Projects = CreateDefault().Projects;
            }
            loaded.Learning ??= new SelfLearningProfile();
            loaded.Personality ??= new PersonalityTraits();
            return loaded;
        }
        catch
        {
            return CreateDefault();
        }
    }

    /// <summary>
    /// Inserts a memory only if a near-duplicate doesn't already exist, keeping M'aid's mind clean.
    /// </summary>
    public static bool AddUniqueMemory(MaidDesktopState state, string category, string content)
    {
        var clean = content.Trim();
        if (clean.Length < 6) return false;

        var normNew = Normalize(clean);
        bool exists = state.Memories.Any(m =>
        {
            var normOld = Normalize(m.Content);
            return normOld == normNew || normOld.Contains(normNew) || normNew.Contains(normOld);
        });
        if (exists) return false;

        state.Memories.Insert(0, new MemoryItem
        {
            Category = category,
            Content = clean
        });

        // Keep memory crisp (max 45 entries) so context stays sharp and lightweight
        if (state.Memories.Count > 45)
        {
            state.Memories = state.Memories.Take(45).ToList();
        }
        return true;
    }

    private static string Normalize(string s) =>
        new string(s.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c)).ToArray()).Trim();

    public static void Save(MaidDesktopState state)
    {
        try
        {
            Directory.CreateDirectory(StateDirectory);
            if (state.RecentHistory.Count > 16)
            {
                state.RecentHistory = state.RecentHistory.TakeLast(16).ToList();
            }
            var json = JsonSerializer.Serialize(state, JsonOpts);
            File.WriteAllText(StateFilePath, json);
        }
        catch
        {
            // Never crash overlay on transient disk lock
        }
    }
}
