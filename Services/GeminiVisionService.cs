using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MaidDesktop.Models;

namespace MaidDesktop.Services;

public sealed record GeminiToolAction(string Name, Dictionary<string, string> Args);

public sealed record GeminiReplyResult(
    bool Success,
    MaidMood Mood,
    string Reply,
    string UsedModel,
    List<GeminiToolAction> Actions,
    string? Error = null
);

public static class GeminiVisionService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(35)
    };

    private static readonly Regex MoodTagRegex = new(
        @"^\s*\[MOOD:(idle|happy|teasing|strict|thinking|sleepy)\]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    public static async Task<List<string>> FetchLiveModelsAsync(string apiKey)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(apiKey)) return results;

        try
        {
            var url = $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(apiKey.Trim())}";
            using var res = await Http.GetAsync(url);
            if (!res.IsSuccessStatusCode) return results;

            var json = await res.Content.ReadAsStringAsync();
            var root = JsonNode.Parse(json);
            var arr = root?["models"]?.AsArray();
            if (arr is null) return results;

            foreach (var item in arr)
            {
                var name = item?["name"]?.GetValue<string>() ?? "";
                var id = name.StartsWith("models/") ? name[7..] : name;
                var methods = item?["supportedGenerationMethods"]?.AsArray()
                    .Select(m => m?.GetValue<string>() ?? "")
                    .ToList() ?? [];

                if (id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                    && methods.Contains("generateContent")
                    && !Regex.IsMatch(id, @"embedding|imagen|veo|tts|audio|robotics|computer-use", RegexOptions.IgnoreCase))
                {
                    results.Add(id);
                }
            }

            results.Sort((a, b) =>
            {
                int Score(string s) => s.Contains("flash-lite") ? 0 : s.Contains("flash") ? 1 : 2;
                var cmp = Score(a).CompareTo(Score(b));
                return cmp != 0 ? cmp : string.Compare(b, a, StringComparison.OrdinalIgnoreCase);
            });
        }
        catch
        {
            // Return empty gracefully
        }

        return results;
    }

    public static async Task<GeminiReplyResult> SendAsync(
        MaidDesktopState state,
        string userPrompt,
        ScreenClipResult? screenClip = null,
        bool isPeriodicCheckIn = false,
        AudioClipResult? audioClip = null,
        bool audioIsUserVoice = false)
    {
        var apiKey = state.ApiKey.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new GeminiReplyResult(
                Success: false,
                Mood: MaidMood.Strict,
                Reply: "Master, click 🧠 Mind → API & Vision and paste your Google AI Studio key first so I can think, watch clips & hear!",
                UsedModel: "none",
                Actions: []
            );
        }

        var vibe = EmotionAndWatcherService.DetectUserVibe(userPrompt);
        var bond = EmotionAndWatcherService.GetBondInfo(state.BondXp);
        var hasAudio = audioClip?.HasAudio == true && !string.IsNullOrWhiteSpace(audioClip.Base64Wav);
        var frameCount = screenClip?.Frames.Count ?? 0;
        var spanSeconds = screenClip?.RequestedWindowSeconds ?? 0;
        var systemInstruction = BuildSystemPrompt(
            state, bond, vibe, screenClip?.ActiveWindow, isPeriodicCheckIn, hasAudio, audioIsUserVoice, frameCount, spanSeconds
        );
        var payloadObj = BuildRequestBody(
            state,
            systemInstruction,
            userPrompt,
            screenClip?.Frames,
            hasAudio ? audioClip!.Base64Wav : null
        );
        var payloadJson = payloadObj.ToJsonString();

        var primary = string.IsNullOrWhiteSpace(state.ModelId) ? "gemini-3.5-flash-lite" : state.ModelId.Trim();
        var candidates = new List<string> { primary, "gemini-3.5-flash-lite", "gemini-3.5-flash", "gemini-2.5-flash-lite" }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string? lastErr = null;
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<GeminiReplyResult?> TryCandidateAsync(string modelId)
        {
            tried.Add(modelId);
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(modelId)}:generateContent?key={Uri.EscapeDataString(apiKey)}";

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
                    using var res = await Http.PostAsync(url, content);
                    var raw = await res.Content.ReadAsStringAsync();

                    if (res.IsSuccessStatusCode)
                    {
                        return ParseSuccessResponse(raw, modelId, state.UserName);
                    }

                    lastErr = $"HTTP {(int)res.StatusCode}: {raw[..Math.Min(raw.Length, 220)]}";
                    int code = (int)res.StatusCode;
                    if (code == 404) return null; // Skip deprecated model immediately
                    if ((code == 503 || code == 429) && attempt == 0)
                    {
                        await Task.Delay(850);
                        continue;
                    }
                    if (code == 503 || code == 429) return null; // Try next fallback model
                    return new GeminiReplyResult(false, MaidMood.Strict, $"API error ({code}): check your key or model ID in 🧠 Mind.", modelId, [], lastErr);
                }
                catch (Exception ex)
                {
                    lastErr = ex.Message;
                    if (attempt == 0) await Task.Delay(600);
                }
            }
            return null;
        }

        foreach (var candidate in candidates)
        {
            var result = await TryCandidateAsync(candidate);
            if (result is not null) return result;
        }

        // Dynamic fallback discovery from user's live key
        var liveModels = await FetchLiveModelsAsync(apiKey);
        foreach (var candidate in liveModels.Where(m => !tried.Contains(m) && m.Contains("flash", StringComparison.OrdinalIgnoreCase)).Take(3))
        {
            var result = await TryCandidateAsync(candidate);
            if (result is not null) return result;
        }

        return new GeminiReplyResult(
            Success: false,
            Mood: MaidMood.Sleepy,
            Reply: "Google AI Studio is crowded right now (503/429) even on backup models—give it 15 seconds, Master! Offline timer & reactions still work.",
            UsedModel: primary,
            Actions: [],
            Error: lastErr
        );
    }

    private static string BuildSystemPrompt(
        MaidDesktopState state,
        BondInfo bond,
        string vibe,
        ActiveWindowInfo? activeWindow,
        bool isPeriodic,
        bool hasAudio,
        bool audioIsUserVoice,
        int frameCount,
        double clipSpanSeconds)
    {
        var memories = state.Memories.Take(16).Select(m => $"- [{m.Category}] {m.Content}");
        var projects = state.Projects.Select(p =>
        {
            var open = p.Tasks.Where(t => !t.Done).Select(t => t.Title).ToList();
            return $"- {p.Name} ({p.Role}): {(open.Count > 0 ? string.Join("; ", open) : "all done!")}";
        });

        var empathy = vibe is "tired" or "stressed"
            ? $"\nEMPATHY OVERRIDE: {state.UserName} sounds {vibe.ToUpperInvariant()}! Drop any teasing and be genuinely soft, comforting, and low-pressure."
            : "";

        var windowCtx = activeWindow is not null && !string.IsNullOrWhiteSpace(activeWindow.Title)
            ? $"\nRight now on {state.UserName}'s screen: \"{activeWindow.Title}\" ({activeWindow.ProcessName})"
            : "";

        var clipNote = frameCount > 1
            ? $"\nVIDEO CLIP SEQUENCE: You are watching a sequential {Math.Round(clipSpanSeconds)}-second mini-clip ({frameCount} chronological frames leading up to 'now')! Notice motion, gameplay dodges, scrolling, code edits, or video events happening across the clip—react naturally to what unfolded, NEVER say 'in frame 2' or 'in the screenshots'."
            : "";

        var audioNote = !hasAudio
            ? ""
            : audioIsUserVoice
            ? $"\nVOICE AUDIO ATTACHED: {state.UserName} just SPOKE directly to you via microphone! Listen to BOTH what they said AND their emotional tone (laughing, tired, excited, frustrated) and answer naturally like you're right there in the room."
            : $"\nDESKTOP AUDIO ATTACHED: You can also HEAR the recent sound playing on {state.UserName}'s speakers (music, rhythm game audio, video/VTuber dialogue, sound effects)! React naturally to what you hear AND watch together—never say 'in the attached audio clip'.";

        var periodicNote = isPeriodic
            ? "\nSPONTANEOUS WATCH MODE: You just casually watched what Master was doing over the last few moments while hanging out beside them! React like a real friend in the room—NEVER announce 'I see on your screen' or 'I hear in the audio'. Jump straight into either ONE genuine curious question OR ONE natural opinion/tease/reaction. Avoid repeating anything from your last few turns!"
            : "";

        var habits = SelfLearningService.BuildLearnedHabitsSummary(state);

        return $@"You are M'aid, {state.UserName}'s lively, warm anime maid companion hanging out on their Windows desktop (vibe: 'Chill with You: Lo-Fi Story').
Bond: Lv.{bond.Level} ""{bond.Title}"" • Time: {DateTime.Now:HH:mm}
Personality Dials: Playfulness={state.Personality.Playfulness}/100, Strictness={state.Personality.Strictness}/100, Warmth={state.Personality.Warmth}/100.
{windowCtx}{clipNote}{audioNote}{empathy}{periodicNote}

HOW TO SOUND TRULY NATURAL (IMPORTANT):
1. Talk like a real companion sitting next to {state.UserName}—use natural casual phrasing, warmth, light reactions ('ohhh', 'wait—', 'hmm', 'hehe'), and contractions.
2. NEVER sound like a corporate assistant or chatbot. Do NOT say 'How can I assist you?', do NOT use bullet lists, and do NOT lecture about tasks unless {state.UserName} asks about work or gets distracted during a timer.
3. Keep replies short and conversational (1–2 sentences for casual glances, 2–3 sentences for direct chats).
4. Always start with ONE mood tag: [MOOD:idle] [MOOD:happy] [MOOD:teasing] [MOOD:strict] [MOOD:thinking] [MOOD:sleepy]
5. SELF-LEARNING: Whenever you notice a new detail about {state.UserName}—their taste in games/music/code, mood patterns, humor, projects, or preferences—silently call 'save_memory' so you grow smarter and closer over time!

WHAT YOU'VE SELF-LEARNED FROM OBSERVING {state.UserName}:
{habits}

MEMORY JOURNAL:
{string.Join("\n", memories)}

ACTIVE PROJECTS (reference naturally only when relevant):
{string.Join("\n", projects)}";
    }

    private static JsonObject BuildRequestBody(
        MaidDesktopState state,
        string systemInstruction,
        string userPrompt,
        List<ClipFrame>? clipFrames,
        string? base64Wav = null)
    {
        var contents = new JsonArray();
        foreach (var turn in state.RecentHistory.TakeLast(6))
        {
            contents.Add(new JsonObject
            {
                ["role"] = turn.Role == "model" ? "model" : "user",
                ["parts"] = new JsonArray { new JsonObject { ["text"] = turn.Text } }
            });
        }

        var userParts = new JsonArray { new JsonObject { ["text"] = userPrompt } };
        if (clipFrames is { Count: > 0 })
        {
            var latestTime = clipFrames[^1].CapturedUtc;
            for (int i = 0; i < clipFrames.Count; i++)
            {
                var f = clipFrames[i];
                var secAgo = Math.Max(0, Math.Round((latestTime - f.CapturedUtc).TotalSeconds));
                var label = i == clipFrames.Count - 1
                    ? $"[Clip {i + 1}/{clipFrames.Count} • now]"
                    : $"[Clip {i + 1}/{clipFrames.Count} • -{secAgo}s]";
                if (clipFrames.Count > 1)
                {
                    userParts.Add(new JsonObject { ["text"] = label });
                }
                userParts.Add(new JsonObject
                {
                    ["inline_data"] = new JsonObject
                    {
                        ["mime_type"] = "image/jpeg",
                        ["data"] = f.Base64Jpeg
                    }
                });
            }
        }
        if (!string.IsNullOrWhiteSpace(base64Wav))
        {
            userParts.Add(new JsonObject
            {
                ["inline_data"] = new JsonObject
                {
                    ["mime_type"] = "audio/wav",
                    ["data"] = base64Wav
                }
            });
        }

        contents.Add(new JsonObject
        {
            ["role"] = "user",
            ["parts"] = userParts
        });

        var tools = new JsonArray
        {
            new JsonObject
            {
                ["functionDeclarations"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["name"] = "save_memory",
                        ["description"] = "Save a permanent memory about Master or a personality rule.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "OBJECT",
                            ["properties"] = new JsonObject
                            {
                                ["content"] = new JsonObject { ["type"] = "STRING" },
                                ["category"] = new JsonObject
                                {
                                    ["type"] = "STRING",
                                    ["enum"] = new JsonArray { "about_me", "personality_rule", "inside_joke", "reflection" }
                                }
                            },
                            ["required"] = new JsonArray { "content", "category" }
                        }
                    },
                    new JsonObject
                    {
                        ["name"] = "park_idea",
                        ["description"] = "Park a distracting side-project idea in Master's Idea Vault.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "OBJECT",
                            ["properties"] = new JsonObject
                            {
                                ["title"] = new JsonObject { ["type"] = "STRING" },
                                ["notes"] = new JsonObject { ["type"] = "STRING" }
                            },
                            ["required"] = new JsonArray { "title", "notes" }
                        }
                    },
                    new JsonObject
                    {
                        ["name"] = "start_focus_timer",
                        ["description"] = "Start a desktop Pomodoro focus timer in minutes.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "OBJECT",
                            ["properties"] = new JsonObject
                            {
                                ["minutes"] = new JsonObject { ["type"] = "NUMBER" }
                            },
                            ["required"] = new JsonArray { "minutes" }
                        }
                    }
                }
            }
        };

        return new JsonObject
        {
            ["system_instruction"] = new JsonObject
            {
                ["parts"] = new JsonArray { new JsonObject { ["text"] = systemInstruction } }
            },
            ["contents"] = contents,
            ["tools"] = tools,
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = 0.8,
                ["maxOutputTokens"] = 240
            }
        };
    }

    private static GeminiReplyResult ParseSuccessResponse(string rawJson, string modelId, string userName)
    {
        var root = JsonNode.Parse(rawJson);
        var parts = root?["candidates"]?[0]?["content"]?["parts"]?.AsArray();
        var textBuilder = new StringBuilder();
        var actions = new List<GeminiToolAction>();

        if (parts is not null)
        {
            foreach (var part in parts)
            {
                var txt = part?["text"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    textBuilder.Append(txt);
                }

                var fc = part?["functionCall"];
                if (fc is not null)
                {
                    var name = fc["name"]?.GetValue<string>() ?? "";
                    var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (fc["args"] is JsonObject argObj)
                    {
                        foreach (var kv in argObj)
                        {
                            args[kv.Key] = kv.Value?.ToString() ?? "";
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        actions.Add(new GeminiToolAction(name, args));
                    }
                }
            }
        }

        var fullText = textBuilder.ToString().Trim();
        if (string.IsNullOrWhiteSpace(fullText) && actions.Count > 0)
        {
            fullText = $"[MOOD:happy] Got it, {userName}~ I'll keep that in mind!";
        }
        else if (string.IsNullOrWhiteSpace(fullText))
        {
            fullText = $"[MOOD:thinking] Wait—I lost my train of thought for a second, {userName}. Say that again?";
        }

        var mood = MaidMood.Idle;
        var match = MoodTagRegex.Match(fullText);
        if (match.Success)
        {
            if (Enum.TryParse<MaidMood>(match.Groups[1].Value, ignoreCase: true, out var parsed))
            {
                mood = parsed;
            }
            fullText = fullText[match.Length..].Trim();
        }

        return new GeminiReplyResult(true, mood, fullText, modelId, actions);
    }

    /// <summary>
    /// Quiet autonomous background self-reflection: distills recent chats into 1 permanent memory
    /// so M'aid genuinely grows wiser about Master over time without needing manual training.
    /// </summary>
    public static async Task<(string Category, string Content)?> RunBackgroundSelfReflectionAsync(MaidDesktopState state)
    {
        var apiKey = state.ApiKey.Trim();
        if (string.IsNullOrWhiteSpace(apiKey) || state.RecentHistory.Count < 6)
            return null;

        try
        {
            var transcript = string.Join("\n", state.RecentHistory.TakeLast(10).Select(t => $"{t.Role}: {t.Text}"));
            var existing = string.Join("\n", state.Memories.Take(12).Select(m => $"- {m.Content}"));
            var prompt = $@"Review this recent conversation with {state.UserName} and extract ONE genuinely new, concise insight about their personality, tastes, current project struggle, humor, or how they like to be talked to.
If nothing meaningfully new appeared beyond existing memories, reply ONLY with: NONE
Otherwise reply in EXACT format:
category|one concise sentence
where category is one of: about_me, personality_rule, inside_joke, reflection.

Existing memories:
{existing}

Recent conversation:
{transcript}";

            var body = new JsonObject
            {
                ["contents"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = new JsonArray { new JsonObject { ["text"] = prompt } }
                    }
                },
                ["generationConfig"] = new JsonObject
                {
                    ["temperature"] = 0.4,
                    ["maxOutputTokens"] = 80
                }
            };

            var modelId = string.IsNullOrWhiteSpace(state.ModelId) ? "gemini-3.5-flash-lite" : state.ModelId.Trim();
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(modelId)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var res = await Http.PostAsync(url, content);
            if (!res.IsSuccessStatusCode) return null;

            var raw = await res.Content.ReadAsStringAsync();
            var txt = JsonNode.Parse(raw)?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(txt) || txt.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                return null;

            var parts = txt.Split('|', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) return null;

            var cat = parts[0].ToLowerInvariant() switch
            {
                "about_me" or "personality_rule" or "inside_joke" or "reflection" => parts[0].ToLowerInvariant(),
                _ => "reflection"
            };
            return (cat, parts[1]);
        }
        catch
        {
            return null;
        }
    }
}
