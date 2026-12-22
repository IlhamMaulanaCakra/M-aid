using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MaidDesktop.Models;
using MaidDesktop.Services;
using WinForms = System.Windows.Forms;

namespace MaidDesktop;

public partial class MainWindow : Window
{
    private const double HandleOnlyWidth = 34;
    private const double PeekToastWidth = 315;
    private const double CollapsedHeight = 148;
    private const double ExpandedWidth = 378;

    private MaidDesktopState _state;
    private MaidMood _currentMood = MaidMood.Teasing;
    private bool _isExpanded = true;
    private bool _ghostMode;
    private bool _busy;

    // Focus timer
    private readonly DispatcherTimer _focusTimer;
    private int _focusSecondsLeft = 25 * 60;
    private bool _focusRunning;

    // Zero-token Active Window Watcher (every 4s)
    private readonly DispatcherTimer _windowWatcherTimer;
    private string _lastWatchedCategory = "";
    private DateTime _lastWatcherSpeakUtc = DateTime.MinValue;

    // Optional Periodic Active Screen Watch (natural jittered <= 30s) + smart diff & self-learning
    private readonly DispatcherTimer _periodicVisionTimer;
    private byte[]? _lastPeriodicFingerprint;
    private string _lastPeriodicWindowTitle = "";
    private string _lastPeekedProcess = "";
    private bool _peekWasClicked;
    private int _consecutiveSkips;
    private int _periodicBackoffMultiplier = 1;
    private bool _settingsOpen;
    private DateTime _lastExpandedUtc = DateTime.MinValue;
    private int _ambientSaveCounter;

    // Peek toast auto-hide timer when sidebar is tucked away
    private readonly DispatcherTimer _peekHideTimer;

    // System tray icon, native WASAPI audio engine & rolling mini-clip buffer
    private readonly AudioCaptureService _audioService = new();
    private readonly RollingScreenClipBuffer _clipBuffer = new();
    private readonly DispatcherTimer _micMaxTimer;
    private WinForms.NotifyIcon? _trayIcon;
    private HwndSource? _hwndSource;

    public MainWindow()
    {
        InitializeComponent();
        _state = StateRepository.Load();

        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _focusTimer.Tick += FocusTimer_Tick;

        _windowWatcherTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _windowWatcherTimer.Tick += WindowWatcherTimer_Tick;

        _periodicVisionTimer = new DispatcherTimer();
        _periodicVisionTimer.Tick += PeriodicVisionTimer_Tick;

        _peekHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(9) };
        _peekHideTimer.Tick += (_, _) => HidePeekToast(ignoredByUser: true);

        _micMaxTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _micMaxTimer.Tick += (_, _) =>
        {
            _micMaxTimer.Stop();
            if (_audioService.IsRecordingMic)
            {
                _ = FinishMicAndSendAsync();
            }
        };

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Deactivated += MainWindow_Deactivated;
    }

    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        // True Game Booster Auto-Hide: clicking back into your game/editor/browser tucks M'aid neatly to the edge
        if (!_state.AutoHideOnDeactivate || !_isExpanded || _settingsOpen || _ghostMode || _audioService.IsRecordingMic) return;
        if ((DateTime.UtcNow - _lastExpandedUtc).TotalMilliseconds < 450) return;

        SetExpanded(false, animate: false);
    }

    private bool IsLeftDocked =>
        string.Equals(_state.DockSide, "Left", StringComparison.OrdinalIgnoreCase);

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Interop.HideFromAltTab(hwnd);
        Win32Interop.RegisterGlobalHotKeys(hwnd);

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        LoadHandleAvatar();
        StartBreathingAnimation();
        SetupTrayIcon();
        ApplyStateToUi();
        ApplyDockStyling();

        SetMood(EmotionAndWatcherService.GetTimeAwareDefaultMood());
        RenderSavedHistory();

        if (string.IsNullOrWhiteSpace(_state.ApiKey))
        {
            AppendChatBubble(
                "assistant",
                $"Welcome to your Game Booster–style desktop sidebar, {_state.UserName}! Click 🧠 Mind to paste your Google AI Studio key, then hit ▶ to tuck me to the edge—or press Alt+M anytime to let me peek at your screen!",
                MaidMood.Teasing
            );
        }
        else if (ChatMessagesPanel.Children.Count == 0)
        {
            AppendChatBubble(
                "assistant",
                $"Sidebar ready, {_state.UserName}! Tuck me to the edge with ▶ while you code or game—click the slim side tab or press Alt+M anytime to slide me out.",
                EmotionAndWatcherService.GetTimeAwareDefaultMood()
            );
        }

        SetExpanded(true, animate: true);
        _windowWatcherTimer.Start();
        ConfigurePeriodicVisionTimer();
        ConfigureDesktopAudioLoopback();
        _clipBuffer.Start(() => _state.PrivacyShieldEnabled);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        StateRepository.Save(_state);
        _audioService.Dispose();
        _clipBuffer.Dispose();

        if (_hwndSource is not null)
        {
            Win32Interop.UnregisterGlobalHotKeys(_hwndSource.Handle);
            _hwndSource.RemoveHook(WndProc);
        }
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == Win32Interop.HOTKEY_LOOK_SCREEN)
            {
                handled = true;
                if (_ghostMode) ToggleGhostMode();
                if (!_isExpanded) SetExpanded(true, animate: true);
                _ = LookAtScreenAsync("Peek at my screen right now and comment naturally on what I'm doing!");
            }
            else if (id == Win32Interop.HOTKEY_GHOST_MODE)
            {
                handled = true;
                ToggleGhostMode();
            }
            else if (id == Win32Interop.HOTKEY_VOICE_MIC)
            {
                handled = true;
                if (_ghostMode) ToggleGhostMode();
                if (!_isExpanded) SetExpanded(true, animate: true);
                ToggleVoiceMic();
            }
        }
        return IntPtr.Zero;
    }

    private void LoadHandleAvatar()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "maid-icon.png");
        if (!File.Exists(iconPath)) return;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(iconPath, UriKind.Absolute);
        bmp.EndInit();
        HandleAvatarImage.Source = bmp;
    }

    private void RenderSavedHistory()
    {
        ChatMessagesPanel.Children.Clear();
        foreach (var turn in _state.RecentHistory.TakeLast(10))
        {
            AppendChatBubble(turn.Role == "model" ? "assistant" : "user", turn.Text, null);
        }
    }

    private void ApplyDockStyling()
    {
        if (IsLeftDocked)
        {
            DrawerBorder.CornerRadius = new CornerRadius(0, 20, 20, 0);
            DrawerBorder.BorderThickness = new Thickness(0, 1.3, 1.3, 1.3);
            ExpandedView.Margin = new Thickness(0, 8, 6, 8);
            CollapseDrawerBtn.Content = "◀";

            EdgeHandleBorder.CornerRadius = new CornerRadius(0, 14, 14, 0);
            EdgeHandleBorder.BorderThickness = new Thickness(0, 1.4, 1.4, 1.4);
            HandleChevronText.Text = "▶";

            Grid.SetColumn(EdgeHandleBorder, 0);
            Grid.SetColumn(PeekToastBorder, 1);
            CollapsedView.ColumnDefinitions[0].Width = GridLength.Auto;
            CollapsedView.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            DrawerBorder.CornerRadius = new CornerRadius(20, 0, 0, 20);
            DrawerBorder.BorderThickness = new Thickness(1.3, 1.3, 0, 1.3);
            ExpandedView.Margin = new Thickness(6, 8, 0, 8);
            CollapseDrawerBtn.Content = "▶";

            EdgeHandleBorder.CornerRadius = new CornerRadius(14, 0, 0, 14);
            EdgeHandleBorder.BorderThickness = new Thickness(1.4, 1.4, 0, 1.4);
            HandleChevronText.Text = "◀";

            Grid.SetColumn(PeekToastBorder, 0);
            Grid.SetColumn(EdgeHandleBorder, 1);
            CollapsedView.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            CollapsedView.ColumnDefinitions[1].Width = GridLength.Auto;
        }
    }

    private void SetExpanded(bool expand, bool animate)
    {
        _isExpanded = expand;
        _peekHideTimer.Stop();
        PeekToastBorder.Visibility = Visibility.Collapsed;

        var area = SystemParameters.WorkArea;
        if (expand)
        {
            _lastExpandedUtc = DateTime.UtcNow;
            CollapsedView.Visibility = Visibility.Collapsed;
            ExpandedView.Visibility = Visibility.Visible;

            Width = ExpandedWidth;
            Height = Math.Min(650, area.Height - 36);
            Top = area.Top + (area.Height - Height) / 2.0;
            Left = IsLeftDocked ? area.Left : area.Right - Width;

            HandleStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 211, 153));

            if (animate)
            {
                var startX = IsLeftDocked ? -ExpandedWidth : ExpandedWidth;
                var slide = new DoubleAnimation
                {
                    From = startX,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(220),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                DrawerSlideTransform.BeginAnimation(TranslateTransform.XProperty, slide);
            }
            else
            {
                DrawerSlideTransform.X = 0;
            }

            ChatScrollViewer.ScrollToEnd();
        }
        else
        {
            ExpandedView.Visibility = Visibility.Collapsed;
            CollapsedView.Visibility = Visibility.Visible;

            Width = HandleOnlyWidth;
            Height = CollapsedHeight;
            Top = area.Top + (area.Height - Height) / 2.0;
            Left = IsLeftDocked ? area.Left : area.Right - Width;
        }
    }

    private void ShowPeekToast(string text, string? sourceProcess = null)
    {
        if (_isExpanded) return;

        _lastPeekedProcess = sourceProcess ?? Win32Interop.GetActiveWindowInfo().ProcessName;
        _peekWasClicked = false;

        var area = SystemParameters.WorkArea;
        PeekToastText.Text = text;
        PeekToastBorder.Visibility = Visibility.Visible;
        HandleStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(251, 191, 36));

        Width = PeekToastWidth;
        Height = CollapsedHeight;
        Top = area.Top + (area.Height - Height) / 2.0;
        Left = IsLeftDocked ? area.Left : area.Right - Width;

        _peekHideTimer.Stop();
        _peekHideTimer.Start();
    }

    private void HidePeekToast(bool ignoredByUser = false)
    {
        _peekHideTimer.Stop();
        if (ignoredByUser && !_peekWasClicked && !string.IsNullOrWhiteSpace(_lastPeekedProcess))
        {
            // Implicit self-learning: Master didn't engage with this peek on this app — soften chattiness slightly
            SelfLearningService.RecordEngagement(_state, _lastPeekedProcess, engaged: false);
        }
        if (_isExpanded) return;

        PeekToastBorder.Visibility = Visibility.Collapsed;
        var area = SystemParameters.WorkArea;
        Width = HandleOnlyWidth;
        Height = CollapsedHeight;
        Left = IsLeftDocked ? area.Left : area.Right - Width;
    }

    private void StartBreathingAnimation()
    {
        var anim = new DoubleAnimation
        {
            From = 0,
            To = -4,
            Duration = TimeSpan.FromSeconds(2.3),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        SpriteFloatTransform.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "M'aid Sidebar (Alt+M Look • Alt+G Ghost)",
            Visible = true
        };

        try
        {
            var iconPng = Path.Combine(AppContext.BaseDirectory, "Assets", "maid-icon.png");
            if (File.Exists(iconPng))
            {
                using var bmp = new Bitmap(iconPng);
                using var small = new Bitmap(bmp, new System.Drawing.Size(32, 32));
                _trayIcon.Icon = System.Drawing.Icon.FromHandle(small.GetHicon());
            }
            else
            {
                _trayIcon.Icon = SystemIcons.Application;
            }
        }
        catch
        {
            _trayIcon.Icon = SystemIcons.Application;
        }

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("💬 Open / Collapse Sidebar", null, (_, _) => Dispatcher.Invoke(() =>
        {
            if (_ghostMode) ToggleGhostMode();
            SetExpanded(!_isExpanded, animate: true);
        }));
        menu.Items.Add("👁 Look & Hear (Alt+M)", null, (_, _) => Dispatcher.Invoke(() =>
        {
            if (_ghostMode) ToggleGhostMode();
            if (!_isExpanded) SetExpanded(true, animate: true);
            _ = LookAtScreenAsync("Peek at my screen right now and comment naturally on what I'm doing!");
        }));
        menu.Items.Add("🎙 Talk to M'aid (Alt+V)", null, (_, _) => Dispatcher.Invoke(() =>
        {
            if (_ghostMode) ToggleGhostMode();
            if (!_isExpanded) SetExpanded(true, animate: true);
            ToggleVoiceMic();
        }));
        menu.Items.Add("👻 Toggle Ghost Mode (Alt+G)", null, (_, _) => Dispatcher.Invoke(ToggleGhostMode));
        menu.Items.Add("⇆ Switch Left / Right Edge", null, (_, _) => Dispatcher.Invoke(FlipDockSide));
        menu.Items.Add("🧠 Open Mind & Settings", null, (_, _) => Dispatcher.Invoke(OpenSettingsWindow));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit M'aid", null, (_, _) => Dispatcher.Invoke(Close));

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() =>
        {
            if (_ghostMode) ToggleGhostMode();
            SetExpanded(true, animate: true);
            Activate();
        });
    }

    private void ApplyStateToUi()
    {
        var bond = EmotionAndWatcherService.GetBondInfo(_state.BondXp);
        BondBadgeText.Text = $"Lv.{bond.Level}";
        PrivacyHintText.Text = _state.PrivacyShieldEnabled ? "🛡️ Privacy Shield On" : "⚠️ Privacy Shield Off";
        LiveWatchToggleBtn.Content = _state.PeriodicVisionEnabled
            ? $"🟢 {_state.PeriodicVisionSeconds}s"
            : "⚪ Off";
        DesktopAudioToggleBtn.Content = _state.DesktopAudioEnabled ? "🎧" : "🔇";
        DesktopAudioToggleBtn.ToolTip = _state.DesktopAudioEnabled
            ? "Desktop Audio Hearing ON (hears music, games & videos on glances)"
            : "Desktop Audio Hearing OFF (click to let M'aid hear desktop audio)";
    }

    private void ConfigureDesktopAudioLoopback()
    {
        if (_state.DesktopAudioEnabled)
        {
            _audioService.StartDesktopLoopback();
        }
        else
        {
            _audioService.StopDesktopLoopback();
        }
    }

    private void ConfigurePeriodicVisionTimer()
    {
        _periodicVisionTimer.Stop();
        if (_state.PeriodicVisionEnabled && _state.PeriodicVisionSeconds >= 10)
        {
            var nextSeconds = SelfLearningService.GetNaturalNextDelaySeconds(
                _state.PeriodicVisionSeconds,
                _periodicBackoffMultiplier
            );
            _periodicVisionTimer.Interval = TimeSpan.FromSeconds(nextSeconds);
            _periodicVisionTimer.Start();
        }
    }

    private void SetMood(MaidMood mood)
    {
        _currentMood = mood;
        MoodStatusText.Text = mood switch
        {
            MaidMood.Happy => "● Pleased",
            MaidMood.Teasing => "● Teasing",
            MaidMood.Strict => "● Strict",
            MaidMood.Thinking => "● Looking...",
            MaidMood.Sleepy => "● Cozy",
            _ => "● Attentive"
        };

        var fileName = mood switch
        {
            MaidMood.Happy => "maid-happy.png",
            MaidMood.Teasing => "maid-teasing.png",
            MaidMood.Strict => "maid-strict.png",
            MaidMood.Thinking => "maid-thinking.png",
            MaidMood.Sleepy => "maid-sleepy.png",
            _ => "maid-idle.png"
        };

        var fullPath = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (!File.Exists(fullPath)) return;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(fullPath, UriKind.Absolute);
        bmp.EndInit();
        MaidSpriteImage.Source = bmp;
    }

    private void AppendChatBubble(string role, string text, MaidMood? mood, string? badgeLine = null)
    {
        if (mood.HasValue) SetMood(mood.Value);

        var isUser = role == "user";
        var border = new Border
        {
            MaxWidth = 295,
            HorizontalAlignment = isUser ? System.Windows.HorizontalAlignment.Right : System.Windows.HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(11, 8, 11, 8),
            CornerRadius = isUser ? new CornerRadius(14, 14, 4, 14) : new CornerRadius(14, 14, 14, 4),
            Background = isUser
                ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(60, 251, 191, 36))
                : new SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 22, 29, 58)),
            BorderBrush = isUser
                ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(110, 251, 191, 36))
                : new SolidColorBrush(System.Windows.Media.Color.FromArgb(35, 255, 255, 255)),
            BorderThickness = new Thickness(1)
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = isUser
                ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(254, 243, 199))
                : new SolidColorBrush(System.Windows.Media.Color.FromRgb(241, 245, 249)),
            FontSize = 12,
            LineHeight = 17.5,
            TextWrapping = TextWrapping.Wrap
        });

        if (!string.IsNullOrWhiteSpace(badgeLine))
        {
            stack.Children.Add(new TextBlock
            {
                Text = badgeLine,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(110, 231, 183)),
                FontSize = 10,
                Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
        }

        border.Child = stack;
        ChatMessagesPanel.Children.Add(border);

        // Keep visual tree light on low-spec laptop
        while (ChatMessagesPanel.Children.Count > 24)
        {
            ChatMessagesPanel.Children.RemoveAt(0);
        }

        ChatScrollViewer.ScrollToEnd();

        if (!isUser && !_isExpanded)
        {
            ShowPeekToast(text);
        }
    }

    private void ToggleGhostMode()
    {
        _ghostMode = !_ghostMode;
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Interop.SetClickThrough(hwnd, _ghostMode);

        if (_ghostMode)
        {
            SetExpanded(false, animate: false);
            RootGrid.Opacity = 0.25;
            HandleStatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
        }
        else
        {
            RootGrid.Opacity = 1.0;
            SetExpanded(true, animate: true);
            AppendChatBubble("assistant", $"Ghost Mode off—I'm back, {_state.UserName}! How was your gaming session?", MaidMood.Happy);
        }
    }

    private void FlipDockSide()
    {
        _state.DockSide = IsLeftDocked ? "Right" : "Left";
        StateRepository.Save(_state);
        ApplyDockStyling();
        SetExpanded(_isExpanded, animate: true);
    }

    private async Task LookAtScreenAsync(string prompt, bool isPeriodic = false)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            SetMood(MaidMood.Thinking);

            // Two clip modes:
            // - Manual (Alt+M / Look): last 8 seconds (5-10s window), up to 4 chronological frames + 8s audio
            // - Automatic (timely glance): full configured interval (e.g. 30s, 60s), up to 5 frames + 10s audio
            double clipWindowSec = isPeriodic ? Math.Max(10, _state.PeriodicVisionSeconds) : 8.0;
            int maxFrames = isPeriodic ? 5 : 4;
            int audioSec = isPeriodic ? 10 : 8;

            var clip = await Task.Run(() =>
                _clipBuffer.SnapshotClip(clipWindowSec, maxFrames, _state.PrivacyShieldEnabled)
            );
            if (!string.IsNullOrWhiteSpace(clip.ActiveWindow.Title))
            {
                ActiveWindowLabel.Text = $"👁 {clip.ActiveWindow.Title}";
            }

            if (!clip.Allowed)
            {
                if (!isPeriodic)
                {
                    AppendChatBubble("assistant", clip.BlockedReason ?? "Privacy Shield paused clip capture.", MaidMood.Idle);
                }
                return;
            }

            // Snapshot recent desktop audio (instant from 10s ring buffer; skipped if silent or on a call)
            AudioClipResult? desktopAudio = _state.DesktopAudioEnabled
                ? _audioService.SnapshotRecentDesktopAudio(_state.PrivacyShieldEnabled, clip.ActiveWindow, audioSec)
                : null;
            bool heardAudio = desktopAudio?.HasAudio == true;

            // Smart Visual Diff + Self-Learned Engagement check for periodic glances
            // If real motion happened across the clip OR desktop audio is playing, keep commenting!
            if (isPeriodic && clip.LatestFingerprint is not null)
            {
                if (!SelfLearningService.ShouldSpeakForApp(_state, clip.ActiveWindow.ProcessName))
                {
                    ConfigurePeriodicVisionTimer();
                    return;
                }

                var diffPct = ScreenCaptureService.ComputeFrameDiffPercent(_lastPeriodicFingerprint, clip.LatestFingerprint);
                var sameTitle = string.Equals(_lastPeriodicWindowTitle, clip.ActiveWindow.Title, StringComparison.OrdinalIgnoreCase);

                if (diffPct < 2.2 && clip.Frames.Count <= 1 && sameTitle && !heardAudio && _consecutiveSkips < 3)
                {
                    _consecutiveSkips++;
                    ConfigurePeriodicVisionTimer();
                    return;
                }

                _consecutiveSkips = 0;
                _lastPeriodicFingerprint = clip.LatestFingerprint;
                _lastPeriodicWindowTitle = clip.ActiveWindow.Title;
            }

            var result = await GeminiVisionService.SendAsync(
                _state,
                prompt,
                clip,
                isPeriodic,
                audioClip: desktopAudio,
                audioIsUserVoice: false
            );
            if (isPeriodic && !result.Success)
            {
                _periodicBackoffMultiplier = Math.Min(4, _periodicBackoffMultiplier + 1);
                ConfigurePeriodicVisionTimer();
                return;
            }

            if (result.Success && _periodicBackoffMultiplier > 1)
            {
                _periodicBackoffMultiplier = 1;
            }
            if (isPeriodic)
            {
                ConfigurePeriodicVisionTimer();
            }

            ApplyGeminiResult(
                prompt,
                result,
                recordUserTurn: !isPeriodic,
                badgePrefix: null,
                sourceProcess: clip.ActiveWindow.ProcessName
            );
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SendChatMessageAsync(string text, bool includeScreen)
    {
        if (_busy || string.IsNullOrWhiteSpace(text)) return;

        AppendChatBubble("user", text, null);

        // Zero-Token Local Reflex check first (0 API calls!)
        if (!includeScreen)
        {
            var reflex = EmotionAndWatcherService.MatchLocalReflex(text, _state.UserName);
            if (reflex is not null)
            {
                if (reflex.StartTimerMinutes.HasValue) StartFocusTimer(reflex.StartTimerMinutes.Value);
                if (reflex.ParkIdea is { } idea)
                {
                    _state.Ideas.Insert(0, new ParkedIdea { Title = idea.Title, Notes = idea.Notes });
                }
                if (reflex.SaveMemory is { } mem)
                {
                    _state.Memories.Insert(0, new MemoryItem { Category = mem.Category, Content = mem.Content });
                }
                _state.BondXp += 4;
                _state.InteractionsCount++;
                StateRepository.Save(_state);
                ApplyStateToUi();
                AppendChatBubble("assistant", reflex.Reply, reflex.Mood, "⚡ Zero-Token Local Reflex");
                return;
            }
        }

        _busy = true;
        SendChatBtn.IsEnabled = false;
        try
        {
            SetMood(MaidMood.Thinking);

            ScreenClipResult? clip = null;
            AudioClipResult? desktopAudio = null;
            if (includeScreen)
            {
                clip = await Task.Run(() => _clipBuffer.SnapshotClip(8.0, 4, _state.PrivacyShieldEnabled));
                if (!clip.Allowed)
                {
                    AppendChatBubble("assistant", clip.BlockedReason ?? "Privacy Shield paused capture.", MaidMood.Idle);
                    return;
                }
                if (_state.DesktopAudioEnabled)
                {
                    desktopAudio = _audioService.SnapshotRecentDesktopAudio(_state.PrivacyShieldEnabled, clip.ActiveWindow, 8);
                }
            }

            var result = await GeminiVisionService.SendAsync(
                _state,
                text,
                clip,
                isPeriodicCheckIn: false,
                audioClip: desktopAudio,
                audioIsUserVoice: false
            );
            ApplyGeminiResult(text, result, recordUserTurn: true, badgePrefix: null, sourceProcess: clip?.ActiveWindow.ProcessName);
        }
        finally
        {
            _busy = false;
            SendChatBtn.IsEnabled = true;
        }
    }

    private void ApplyGeminiResult(string userPrompt, GeminiReplyResult result, bool recordUserTurn, string? badgePrefix = null, string? sourceProcess = null)
    {
        var badges = new List<string>();
        if (!string.IsNullOrWhiteSpace(badgePrefix)) badges.Add(badgePrefix);

        foreach (var act in result.Actions)
        {
            if (act.Name == "save_memory" && act.Args.TryGetValue("content", out var content) && !string.IsNullOrWhiteSpace(content))
            {
                var cat = act.Args.TryGetValue("category", out var c) && !string.IsNullOrWhiteSpace(c) ? c : "about_me";
                if (StateRepository.AddUniqueMemory(_state, cat, content))
                {
                    _state.BondXp += 6;
                    badges.Add("🧠 learned something new");
                }
            }
            else if (act.Name == "park_idea" && act.Args.TryGetValue("title", out var title) && !string.IsNullOrWhiteSpace(title))
            {
                var notes = act.Args.TryGetValue("notes", out var n) ? n : "Parked from sidebar chat.";
                _state.Ideas.Insert(0, new ParkedIdea { Title = title, Notes = notes });
                _state.BondXp += 4;
                badges.Add($"💡 parked \"{title}\"");
            }
            else if (act.Name == "start_focus_timer" && act.Args.TryGetValue("minutes", out var mStr) && double.TryParse(mStr, out var mins))
            {
                StartFocusTimer(Math.Clamp((int)Math.Round(mins), 1, 120));
                badges.Add($"⏱ {(int)Math.Round(mins)}m timer");
            }
        }

        if (result.Success)
        {
            if (recordUserTurn)
            {
                _state.RecentHistory.Add(new ChatTurn { Role = "user", Text = userPrompt });
                SelfLearningService.RecordEngagement(_state, sourceProcess ?? _lastPeekedProcess, engaged: true);
            }
            _state.RecentHistory.Add(new ChatTurn { Role = "model", Text = result.Reply });
            _state.BondXp += 4;
            _state.InteractionsCount++;
            _state.TurnsSinceLastReflection++;
            _state.LastUserVibe = EmotionAndWatcherService.DetectUserVibe(userPrompt);
            StateRepository.Save(_state);
            ApplyStateToUi();

            // Quiet autonomous self-reflection every 12 turns to distill lasting understanding
            if (_state.TurnsSinceLastReflection >= 12)
            {
                _state.TurnsSinceLastReflection = 0;
                _ = RunSilentReflectionAsync();
            }
        }

        var badgeLine = badges.Count > 0 ? string.Join(" • ", badges) : null;
        AppendChatBubble("assistant", result.Reply, result.Mood, badgeLine);
        if (!_isExpanded && !string.IsNullOrWhiteSpace(sourceProcess))
        {
            _lastPeekedProcess = sourceProcess;
        }
    }

    private async Task RunSilentReflectionAsync()
    {
        var insight = await GeminiVisionService.RunBackgroundSelfReflectionAsync(_state);
        if (insight is { } learned && StateRepository.AddUniqueMemory(_state, learned.Category, learned.Content))
        {
            _state.BondXp += 8;
            StateRepository.Save(_state);
            Dispatcher.Invoke(ApplyStateToUi);
        }
    }

    private void StartFocusTimer(int minutes)
    {
        _focusSecondsLeft = minutes * 60;
        _focusRunning = true;
        TimerBadge.Visibility = Visibility.Visible;
        HandleTimerMini.Visibility = Visibility.Visible;
        UpdateTimerDisplay();
        FocusTimerBtn.Content = "⏸ Pause";
        _focusTimer.Start();
    }

    private void UpdateTimerDisplay()
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, _focusSecondsLeft));
        TimerBadgeText.Text = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
        HandleTimerMini.Text = $"{Math.Max(1, (int)Math.Ceiling(ts.TotalMinutes))}m";
    }

    private void FocusTimer_Tick(object? sender, EventArgs e)
    {
        _focusSecondsLeft--;
        if (_focusSecondsLeft <= 0)
        {
            _focusTimer.Stop();
            _focusRunning = false;
            TimerBadge.Visibility = Visibility.Collapsed;
            HandleTimerMini.Visibility = Visibility.Collapsed;
            FocusTimerBtn.Content = "⏱ 25m";
            _state.BondXp += 12;
            StateRepository.Save(_state);
            ApplyStateToUi();
            if (_ghostMode) ToggleGhostMode();
            AppendChatBubble(
                "assistant",
                $"Time's up, {_state.UserName}! Awesome focus sprint (+12 Bond XP). Stretch your shoulders and grab water!",
                MaidMood.Happy
            );
            return;
        }
        UpdateTimerDisplay();
    }

    private void WindowWatcherTimer_Tick(object? sender, EventArgs e)
    {
        var active = Win32Interop.GetActiveWindowInfo();
        if (!string.IsNullOrWhiteSpace(active.Title) && !active.ProcessName.Equals("MaidDesktop", StringComparison.OrdinalIgnoreCase))
        {
            ActiveWindowLabel.Text = $"Active: {active.ProcessName}";
            // Zero-token ambient self-learning of Master's daily routines & apps
            SelfLearningService.RecordAmbientTick(_state, active);
            _ambientSaveCounter++;
            if (_ambientSaveCounter >= 15) // Save ambient learning ~every 60s
            {
                _ambientSaveCounter = 0;
                StateRepository.Save(_state);
            }
        }

        if (!_state.ActiveWindowWatcherEnabled || _busy || _ghostMode) return;
        var cooldownSeconds = _state.PeriodicVisionEnabled ? 60 : 180;
        if ((DateTime.UtcNow - _lastWatcherSpeakUtc).TotalSeconds < cooldownSeconds) return;

        var reaction = EmotionAndWatcherService.EvaluateWindowChange(active, _lastWatchedCategory, _focusRunning, _state);
        if (reaction is not null)
        {
            _lastWatchedCategory = reaction.Category;
            _lastWatcherSpeakUtc = DateTime.UtcNow;
            AppendChatBubble("assistant", reaction.Line, reaction.Mood);
        }
    }

    private void PeriodicVisionTimer_Tick(object? sender, EventArgs e)
    {
        if (!_state.PeriodicVisionEnabled || _busy || _ghostMode || string.IsNullOrWhiteSpace(_state.ApiKey))
            return;

        // Alternate natural prompts so she switches between asking questions and giving lively opinions!
        var askQuestion = (DateTime.Now.Second / 15 + _state.InteractionsCount) % 2 == 0;
        var prompt = askQuestion
            ? "Glance at Master's screen right now and ask ONE curious, playful, or helpful question about what they are doing, coding, watching, or playing."
            : "Glance at Master's screen right now and share ONE fun, genuine opinion, playful tease, or encouraging reaction about what you see.";

        _ = LookAtScreenAsync(prompt, isPeriodic: true);
    }

    private void ToggleLiveWatch_Click(object sender, RoutedEventArgs e)
    {
        _state.PeriodicVisionEnabled = !_state.PeriodicVisionEnabled;
        _periodicBackoffMultiplier = 1;
        _lastPeriodicFingerprint = null;
        StateRepository.Save(_state);
        ApplyStateToUi();
        ConfigurePeriodicVisionTimer();

        AppendChatBubble(
            "assistant",
            _state.PeriodicVisionEnabled
                ? $"Active Screen Watch ON (every {_state.PeriodicVisionSeconds}s), {_state.UserName}! I'll keep an eye on what you're doing and chat whenever things change~"
                : $"Paused automatic screen watch, {_state.UserName}. Press Alt+M or click 👁 Look anytime you want me to peek!",
            _state.PeriodicVisionEnabled ? MaidMood.Happy : MaidMood.Idle
        );
    }

    private void OpenSettingsWindow()
    {
        _settingsOpen = true;
        try
        {
            var win = new SettingsWindow(_state) { Owner = this };
            win.ShowDialog();
            StateRepository.Save(_state);
            ApplyStateToUi();
            ConfigurePeriodicVisionTimer();
            ConfigureDesktopAudioLoopback();
        }
        finally
        {
            _settingsOpen = false;
        }
    }

    private void ToggleDesktopAudio_Click(object sender, RoutedEventArgs e)
    {
        _state.DesktopAudioEnabled = !_state.DesktopAudioEnabled;
        StateRepository.Save(_state);
        ApplyStateToUi();
        ConfigureDesktopAudioLoopback();

        AppendChatBubble(
            "assistant",
            _state.DesktopAudioEnabled
                ? $"Ears on, {_state.UserName}! Now I can hear your music, games, and videos whenever I glance over~"
                : $"Muted my desktop hearing, {_state.UserName}. Click 🔇 anytime if you want me listening to your tracks again!",
            _state.DesktopAudioEnabled ? MaidMood.Happy : MaidMood.Idle
        );
    }

    private void ToggleVoiceMic_Click(object sender, RoutedEventArgs e) => ToggleVoiceMic();

    private void ToggleVoiceMic()
    {
        if (_busy) return;

        if (!_audioService.IsRecordingMic)
        {
            if (_audioService.StartMicRecording())
            {
                VoiceMicBtn.Content = "⏹";
                VoiceMicBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(225, 29, 72));
                MoodStatusText.Text = "● Listening...";
                SetMood(MaidMood.Idle);
                _micMaxTimer.Stop();
                _micMaxTimer.Start();
            }
            else
            {
                AppendChatBubble("assistant", "Hmm, I couldn't open your microphone—check your Windows default mic device!", MaidMood.Thinking);
            }
        }
        else
        {
            _micMaxTimer.Stop();
            _ = FinishMicAndSendAsync();
        }
    }

    private async Task FinishMicAndSendAsync()
    {
        VoiceMicBtn.Content = "🎙";
        VoiceMicBtn.ClearValue(System.Windows.Controls.Control.BackgroundProperty);

        var micClip = await Task.Run(() => _audioService.StopMicRecording());
        if (!micClip.HasAudio)
        {
            AppendChatBubble("assistant", micClip.SkipReason ?? "Didn't catch that, Master—try speaking a bit closer!", MaidMood.Thinking);
            return;
        }

        _busy = true;
        SendChatBtn.IsEnabled = false;
        try
        {
            AppendChatBubble("user", $"🎙 [Voice message • {micClip.DurationSeconds:0.0}s]", null);
            SetMood(MaidMood.Thinking);

            ScreenClipResult? screenClip = null;
            if (AttachScreenCheck.IsChecked == true)
            {
                screenClip = await Task.Run(() => _clipBuffer.SnapshotClip(8.0, 4, _state.PrivacyShieldEnabled));
                if (!screenClip.Allowed) screenClip = null;
            }

            var result = await GeminiVisionService.SendAsync(
                _state,
                "Listen carefully to Master's voice message and reply naturally in character!",
                screenClip,
                isPeriodicCheckIn: false,
                audioClip: micClip,
                audioIsUserVoice: true
            );

            ApplyGeminiResult(
                "[Voice message]",
                result,
                recordUserTurn: true,
                badgePrefix: null,
                sourceProcess: screenClip?.ActiveWindow.ProcessName
            );
        }
        finally
        {
            _busy = false;
            SendChatBtn.IsEnabled = true;
        }
    }

    // --- UI EVENT HANDLERS ---

    private void EdgeHandle_Click(object sender, MouseButtonEventArgs e)
    {
        SetExpanded(true, animate: true);
        Activate();
        ChatInputBox.Focus();
    }

    private void PeekToast_Click(object sender, MouseButtonEventArgs e)
    {
        _peekWasClicked = true;
        SelfLearningService.RecordEngagement(_state, _lastPeekedProcess, engaged: true);
        SetExpanded(true, animate: true);
        Activate();
        ChatInputBox.Focus();
    }

    private void CollapseSidebar_Click(object sender, RoutedEventArgs e)
    {
        SetExpanded(false, animate: false);
    }

    private void FlipDockSide_Click(object sender, RoutedEventArgs e) => FlipDockSide();

    private void LookAtScreen_Click(object sender, RoutedEventArgs e)
    {
        _ = LookAtScreenAsync("Look at my screen right now! Tell me what you notice and react naturally (or help if you see a bug/code/game).");
    }

    private void ToggleFocusTimer_Click(object sender, RoutedEventArgs e)
    {
        if (_focusRunning)
        {
            _focusTimer.Stop();
            _focusRunning = false;
            FocusTimerBtn.Content = "▶ Resume";
            AppendChatBubble("assistant", $"Timer paused at {TimerBadgeText.Text}, {_state.UserName}. Catch your breath!", MaidMood.Idle);
        }
        else
        {
            if (_focusSecondsLeft <= 0 || TimerBadge.Visibility != Visibility.Visible)
            {
                _focusSecondsLeft = 25 * 60;
            }
            _focusRunning = true;
            TimerBadge.Visibility = Visibility.Visible;
            HandleTimerMini.Visibility = Visibility.Visible;
            UpdateTimerDisplay();
            FocusTimerBtn.Content = "⏸ Pause";
            _focusTimer.Start();
            AppendChatBubble("assistant", $"25-minute focus sprint started, {_state.UserName}! Tuck me to the side with ▶—I'll watch for distractions~", MaidMood.Happy);
        }
    }

    private void ToggleGhostMode_Click(object sender, RoutedEventArgs e) => ToggleGhostMode();

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsWindow();

    private void MaidSprite_Tap(object sender, MouseButtonEventArgs e)
    {
        var (mood, line) = EmotionAndWatcherService.GetTapReaction(_state);
        _state.BondXp += 2;
        _state.InteractionsCount++;
        StateRepository.Save(_state);
        ApplyStateToUi();
        AppendChatBubble("assistant", line, mood);
    }

    private void SendChat_Click(object sender, RoutedEventArgs e)
    {
        var text = ChatInputBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        ChatInputBox.Text = "";
        var attach = AttachScreenCheck.IsChecked == true;
        _ = SendChatMessageAsync(text, attach);
    }

    private void ChatInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SendChat_Click(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            SetExpanded(false, animate: false);
        }
    }

    private void Sidebar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var cm = new ContextMenu();

        var toggle = new MenuItem { Header = _isExpanded ? "▶ Collapse to Side Handle" : "◀ Expand Sidebar" };
        toggle.Click += (_, _) => SetExpanded(!_isExpanded, animate: true);
        cm.Items.Add(toggle);

        var look = new MenuItem { Header = "👁 Look at Screen (Alt+M)" };
        look.Click += (_, _) =>
        {
            if (!_isExpanded) SetExpanded(true, animate: true);
            LookAtScreen_Click(this, new RoutedEventArgs());
        };
        cm.Items.Add(look);

        var ghost = new MenuItem { Header = "👻 Toggle Ghost Mode (Alt+G)" };
        ghost.Click += (_, _) => ToggleGhostMode();
        cm.Items.Add(ghost);

        var flip = new MenuItem { Header = "⇆ Switch Left / Right Edge" };
        flip.Click += (_, _) => FlipDockSide();
        cm.Items.Add(flip);

        var mind = new MenuItem { Header = "🧠 Mind, Projects & Settings" };
        mind.Click += (_, _) => OpenSettingsWindow();
        cm.Items.Add(mind);

        cm.Items.Add(new Separator());
        var exit = new MenuItem { Header = "Quit M'aid" };
        exit.Click += (_, _) => Close();
        cm.Items.Add(exit);

        cm.IsOpen = true;
    }
}
