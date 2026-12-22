using System.Windows;
using System.Windows.Controls;
using MaidDesktop.Models;
using MaidDesktop.Services;

namespace MaidDesktop;

public partial class SettingsWindow : Window
{
    private readonly MaidDesktopState _state;

    public SettingsWindow(MaidDesktopState state)
    {
        InitializeComponent();
        _state = state;
        LoadFromState();
    }

    private void LoadFromState()
    {
        UserNameBox.Text = _state.UserName;
        ApiKeyBox.Password = _state.ApiKey;

        ModelCombo.Items.Clear();
        foreach (var preset in new[] { "gemini-3.5-flash-lite", "gemini-3.5-flash", "gemini-2.5-flash-lite" })
        {
            ModelCombo.Items.Add(preset);
        }
        ModelCombo.Text = string.IsNullOrWhiteSpace(_state.ModelId) ? "gemini-3.5-flash-lite" : _state.ModelId;

        AutoHideCheck.IsChecked = _state.AutoHideOnDeactivate;
        WatcherCheck.IsChecked = _state.ActiveWindowWatcherEnabled;
        DesktopAudioCheck.IsChecked = _state.DesktopAudioEnabled;
        PrivacyCheck.IsChecked = _state.PrivacyShieldEnabled;
        PeriodicCheck.IsChecked = _state.PeriodicVisionEnabled;
        PeriodicSecondsCombo.Text = _state.PeriodicVisionSeconds.ToString();

        var bond = EmotionAndWatcherService.GetBondInfo(_state.BondXp);
        BondHeaderText.Text = $"Bond Lv.{bond.Level} — {bond.Title} ({_state.BondXp} XP • {_state.InteractionsCount} interactions)";
        BondProgressBar.Value = bond.ProgressPct;

        PlayfulSlider.Value = _state.Personality.Playfulness;
        StrictSlider.Value = _state.Personality.Strictness;
        WarmthSlider.Value = _state.Personality.Warmth;
        UpdateSliderLabels();

        RefreshMemories();
        RefreshProjects();
        RefreshIdeas();
    }

    private void UpdateSliderLabels()
    {
        if (PlayfulVal is null) return;
        PlayfulVal.Text = $"{(int)PlayfulSlider.Value}%";
        StrictVal.Text = $"{(int)StrictSlider.Value}%";
        WarmthVal.Text = $"{(int)WarmthSlider.Value}%";
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSliderLabels();
    }

    private void RefreshMemories()
    {
        MemoriesList.Items.Clear();
        foreach (var mem in _state.Memories)
        {
            MemoriesList.Items.Add($"[{mem.Category}] {mem.Content}");
        }
    }

    private void RefreshIdeas()
    {
        IdeasList.Items.Clear();
        foreach (var idea in _state.Ideas)
        {
            IdeasList.Items.Add($"{idea.Title} — {idea.Notes}");
        }
    }

    private void RefreshProjects()
    {
        ProjectsPanel.Children.Clear();
        foreach (var proj in _state.Projects)
        {
            var card = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(11, 15, 32)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = $"{proj.Name}  ({proj.Role})",
                FontWeight = FontWeights.SemiBold,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(252, 211, 77)),
                Margin = new Thickness(0, 0, 0, 5)
            });

            foreach (var task in proj.Tasks)
            {
                var cb = new System.Windows.Controls.CheckBox
                {
                    Content = task.Title,
                    IsChecked = task.Done,
                    Foreground = System.Windows.Media.Brushes.WhiteSmoke,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                cb.Checked += (_, _) =>
                {
                    task.Done = true;
                    _state.BondXp += 8;
                };
                cb.Unchecked += (_, _) => task.Done = false;
                stack.Children.Add(cb);
            }

            var addDock = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var tb = new System.Windows.Controls.TextBox
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 27, 52)),
                Foreground = System.Windows.Media.Brushes.White,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(50, 255, 255, 255)),
                Padding = new Thickness(6, 3, 6, 3)
            };
            var addBtn = new System.Windows.Controls.Button
            {
                Content = "+ Task",
                Style = (Style)FindResource("PillButtonStyle"),
                Margin = new Thickness(6, 0, 0, 0)
            };
            addBtn.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(tb.Text)) return;
                proj.Tasks.Insert(0, new TaskItem { Title = tb.Text.Trim() });
                RefreshProjects();
            };
            DockPanel.SetDock(addBtn, Dock.Right);
            addDock.Children.Add(addBtn);
            addDock.Children.Add(tb);
            stack.Children.Add(addDock);

            card.Child = stack;
            ProjectsPanel.Children.Add(card);
        }
    }

    private async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Password.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            StatusFooter.Text = "Paste your Google AI Studio API key first.";
            return;
        }
        FetchModelsBtn.IsEnabled = false;
        StatusFooter.Text = "Fetching live models from Google AI Studio...";
        try
        {
            var models = await GeminiVisionService.FetchLiveModelsAsync(key);
            if (models.Count > 0)
            {
                var current = ModelCombo.Text;
                ModelCombo.Items.Clear();
                foreach (var m in models) ModelCombo.Items.Add(m);
                ModelCombo.Text = models.Contains(current) ? current : models[0];
                StatusFooter.Text = $"Found {models.Count} active Gemini models!";
            }
            else
            {
                StatusFooter.Text = "No models returned — verify your API key.";
            }
        }
        finally
        {
            FetchModelsBtn.IsEnabled = true;
        }
    }

    private void AddMemory_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NewMemoryBox.Text)) return;
        var cat = (MemoryCategoryCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "about_me";
        _state.Memories.Insert(0, new MemoryItem
        {
            Category = cat,
            Content = NewMemoryBox.Text.Trim()
        });
        _state.BondXp += 6;
        NewMemoryBox.Text = "";
        RefreshMemories();
        StatusFooter.Text = "Saved to M'aid's Memory Journal (+6 Bond XP)!";
    }

    private void DeleteMemory_Click(object sender, RoutedEventArgs e)
    {
        var idx = MemoriesList.SelectedIndex;
        if (idx >= 0 && idx < _state.Memories.Count)
        {
            _state.Memories.RemoveAt(idx);
            RefreshMemories();
        }
    }

    private void AddIdea_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NewIdeaBox.Text)) return;
        _state.Ideas.Insert(0, new ParkedIdea
        {
            Title = NewIdeaBox.Text.Trim(),
            Notes = "Parked until the 3 flagship projects ship."
        });
        NewIdeaBox.Text = "";
        RefreshIdeas();
    }

    private void DeleteIdea_Click(object sender, RoutedEventArgs e)
    {
        var idx = IdeasList.SelectedIndex;
        if (idx >= 0 && idx < _state.Ideas.Count)
        {
            _state.Ideas.RemoveAt(idx);
            RefreshIdeas();
        }
    }

    private void SaveClose_Click(object sender, RoutedEventArgs e)
    {
        _state.UserName = string.IsNullOrWhiteSpace(UserNameBox.Text) ? "Master" : UserNameBox.Text.Trim();
        _state.ApiKey = ApiKeyBox.Password.Trim();
        _state.ModelId = string.IsNullOrWhiteSpace(ModelCombo.Text) ? "gemini-3.5-flash-lite" : ModelCombo.Text.Trim();
        _state.AutoHideOnDeactivate = AutoHideCheck.IsChecked == true;
        _state.ActiveWindowWatcherEnabled = WatcherCheck.IsChecked == true;
        _state.DesktopAudioEnabled = DesktopAudioCheck.IsChecked == true;
        _state.PrivacyShieldEnabled = PrivacyCheck.IsChecked == true;
        _state.PeriodicVisionEnabled = PeriodicCheck.IsChecked == true;
        if (int.TryParse(PeriodicSecondsCombo.Text, out var secs))
        {
            _state.PeriodicVisionSeconds = Math.Clamp(secs, 10, 600);
        }

        _state.Personality.Playfulness = (int)PlayfulSlider.Value;
        _state.Personality.Strictness = (int)StrictSlider.Value;
        _state.Personality.Warmth = (int)WarmthSlider.Value;

        StateRepository.Save(_state);
        Close();
    }
}
