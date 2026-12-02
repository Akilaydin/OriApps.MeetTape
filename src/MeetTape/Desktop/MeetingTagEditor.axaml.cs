using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace OriApps.MeetTape.Desktop;

public sealed partial class MeetingTagEditor : UserControl
{
    private string[] tags = [];
    private Func<IReadOnlyList<string>> recent = () => [];
    private Func<string[], Task> apply = _ => Task.CompletedTask;
    private bool showSuggestions;
    internal bool IsBusy { get; private set; }
    internal event Action<bool>? EditFinished;

    private TextBox Input => this.FindControl<TextBox>("TagInput")!;
    private WrapPanel SuggestionPanel => this.FindControl<WrapPanel>("SuggestionChips")!;

    public MeetingTagEditor()
    {
        AvaloniaXamlLoader.Load(this);
        Input.AddHandler(InputElement.KeyDownEvent, InputKeyDown, RoutingStrategies.Tunnel);
        AddHandler(InputElement.LostFocusEvent, (_, _) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsKeyboardFocusWithin) { showSuggestions = false; RenderSuggestions(); }
            }), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    internal void Reset(IEnumerable<string> initialTags, Func<IReadOnlyList<string>> recentTags, Func<string[], Task> persist)
    {
        tags = [.. initialTags];
        recent = recentTags;
        apply = persist;
        showSuggestions = false;
        Input.Text = "";
        SetError(null);
        Render();
    }

    private void InputFocused(object? sender, FocusChangedEventArgs e)
    {
        showSuggestions = true;
        RenderSuggestions();
    }

    private void InputChanged(object? sender, TextChangedEventArgs e) => RenderSuggestions();

    private async void InputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && SuggestionPanel.Children.FirstOrDefault() is Button first)
        {
            e.Handled = true;
            first.Focus();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitPendingAsync();
        }
    }

    private async void AddClicked(object? sender, RoutedEventArgs e) => await CommitPendingAsync();

    internal Task<bool> CommitPendingAsync() => AddAsync(Input.Text ?? "");

    private async Task<bool> AddAsync(string value)
    {
        if (IsBusy) return false;
        string tag = value.Trim();
        if (tag.Length == 0) { SetError(null); return true; }
        if (tag.Length > 60 || tag.Any(char.IsControl))
        {
            SetError("Use up to 60 characters and no control characters per tag.");
            return false;
        }
        string canonical = recent().FirstOrDefault(existing => existing.Equals(tag, StringComparison.OrdinalIgnoreCase)) ?? tag;
        if (!tags.Contains(canonical, StringComparer.OrdinalIgnoreCase) && !await ApplyAsync([canonical, .. tags]))
            return false;
        showSuggestions = false;
        Input.Text = "";
        SetError(null);
        Render();
        return true;
    }

    private async Task<bool> ApplyAsync(string[] updated)
    {
        if (IsBusy) return false;
        IsBusy = true;
        var surface = this.FindControl<StackPanel>("EditorSurface")!;
        surface.IsEnabled = false;
        bool saved = false;
        try
        {
            await apply(updated);
            tags = updated;
            saved = true;
            SetError(null);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            SetError("Could not save tags. Check access to the meeting folder and try again.");
            return false;
        }
        finally
        {
            surface.IsEnabled = true;
            IsBusy = false;
            EditFinished?.Invoke(saved);
        }
    }

    private void Render()
    {
        var chips = this.FindControl<WrapPanel>("TagChips")!;
        chips.Children.Clear();
        foreach (string tag in tags)
        {
            var chip = new Button { Content = $"{tag} ×", Margin = new(0, 0, 6, 4), Classes = { "Outline" } };
            ToolTip.SetTip(chip, $"Remove {tag}");
            chip.Click += async (_, _) =>
            {
                if (await ApplyAsync(tags.Where(t => !t.Equals(tag, StringComparison.OrdinalIgnoreCase)).ToArray()))
                    Render();
            };
            chips.Children.Add(chip);
        }
        RenderSuggestions();
    }

    private void RenderSuggestions()
    {
        if (this.FindControl<StackPanel>("Suggestions") is not { } panel) return;
        var chips = SuggestionPanel;
        chips.Children.Clear();
        string query = Input.Text?.Trim() ?? "";
        panel.IsVisible = false;
        if (!showSuggestions) return;
        foreach (var tag in recent().Where(t => !tags.Contains(t, StringComparer.OrdinalIgnoreCase)
                     && t.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(query.Length == 0 ? 5 : 8))
        {
            var suggestion = new Button { Content = tag, Margin = new(0, 0, 6, 4), Classes = { "Outline" } };
            suggestion.Click += async (_, _) =>
            {
                if (await AddAsync(tag)) Input.Focus();
            };
            chips.Children.Add(suggestion);
        }
        this.FindControl<TextBlock>("SuggestionsLabel")!.Text = query.Length == 0 ? "Recent tags" : "Matching tags";
        panel.IsVisible = chips.Children.Count > 0;
    }

    private void SetError(string? error)
    {
        var label = this.FindControl<TextBlock>("TagError")!;
        label.Text = error;
        label.IsVisible = error is not null;
    }
}
