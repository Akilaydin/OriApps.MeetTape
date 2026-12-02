using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using OriApps.MeetTape.Sessions;

namespace OriApps.MeetTape.Desktop;

public sealed partial class MeetingDetailsWindow : Window
{
    private readonly MainViewModel model;
    private readonly SessionRow original;
    private readonly Func<string, Task> copy;
    private readonly List<string> tags;
    private bool saving;

    internal MeetingDetailsWindow(MainViewModel model, SessionRow row, Func<string, Task> copy, bool edit)
    {
        this.model = model;
        original = row;
        this.copy = copy;
        tags = [.. row.Tags];
        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBox>("TitleEditor")!.Text = row.Title == "Unnamed meeting" && row.CustomTitle is null ? "" : row.Title;
        this.FindControl<Border>("LibraryEditor")!.IsVisible = row.CanEditLibrary;
        this.FindControl<Button>("SaveLibrary")!.IsVisible = row.CanEditLibrary;
        var editor = this.FindControl<AutoCompleteBox>("TagEditor")!;
        editor.AddHandler(InputElement.KeyDownEvent, TagKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        model.PropertyChanged += ModelChanged;
        Closed += (_, _) => model.PropertyChanged -= ModelChanged;
        if (edit) Opened += (_, _) => this.FindControl<TextBox>("TitleEditor")!.Focus();
        RenderTags();
        RefreshDetails();
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshDetails();

    private void RefreshDetails()
    {
        var row = model.CurrentMeeting(original);
        this.FindControl<TextBlock>("DetailsTitle")!.Text = row?.Title ?? original.Title;
        this.FindControl<TextBlock>("DetailsOverview")!.Text = row is null ? "Meeting no longer available" :
            $"{row.Date} · {row.Duration} · {row.DisplayStatus}";
        this.FindControl<TextBlock>("DetailsProfile")!.Text = row?.TranscriptionProfile ?? "";
        this.FindControl<TextBox>("MeetingDetailsText")!.Text = row is null ? "Meeting no longer available." :
            string.Join(Environment.NewLine, new[] { row.ProcessingLabel, row.Details, row.Diagnostic }.Where(s => !string.IsNullOrWhiteSpace(s)));
        this.FindControl<Button>("SaveLibrary")!.IsEnabled = row?.CanEditLibrary == true && !saving;
    }

    private void TagKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var editor = this.FindControl<AutoCompleteBox>("TagEditor")!;
        if (editor.IsDropDownOpen && editor.SelectedItem is null) { editor.IsDropDownOpen = false; }
        AddTag();
        e.Handled = true;
    }

    private void AddTagClick(object? sender, RoutedEventArgs e) => AddTag();

    private void AddTag()
    {
        var input = this.FindControl<AutoCompleteBox>("TagEditor")!;
        string tag = (input.Text ?? "").Trim();
        if (tag.Length == 0) return;
        if (tag.Length > 60 || tag.Any(char.IsControl)) { ShowError("Use up to 60 characters per tag."); return; }
        string canonical = model.KnownTags.FirstOrDefault(value => value.Equals(tag, StringComparison.OrdinalIgnoreCase)) ?? tag;
        if (!tags.Contains(canonical, StringComparer.OrdinalIgnoreCase)) tags.Add(canonical);
        input.IsDropDownOpen = false;
        input.SelectedItem = null;
        input.Text = "";
        this.FindControl<TextBlock>("EditError")!.IsVisible = false;
        RenderTags();
    }

    private void RenderTags()
    {
        var chips = this.FindControl<WrapPanel>("TagChips")!;
        chips.Children.Clear();
        foreach (string tag in tags)
        {
            var chip = new Button { Content = $"{tag} ×", Margin = new(0, 0, 6, 4), Classes = { "Outline" } };
            ToolTip.SetTip(chip, $"Remove {tag}");
            chip.Click += (_, _) => { tags.Remove(tag); RenderTags(); };
            chips.Children.Add(chip);
        }
        this.FindControl<AutoCompleteBox>("TagEditor")!.ItemsSource = model.KnownTags
            .Where(tag => !tags.Contains(tag, StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    private void ShowError(string message)
    {
        var error = this.FindControl<TextBlock>("EditError")!;
        error.Text = message;
        error.IsVisible = true;
    }

    private async void SaveClick(object? sender, RoutedEventArgs e)
    {
        if (saving || model.CurrentMeeting(original) is not { CanEditLibrary: true } row) return;
        string title = (this.FindControl<TextBox>("TitleEditor")!.Text ?? "").Trim();
        if (title.Any(char.IsControl) || (title.Length == 0 && original.Title != "Unnamed meeting"))
        { ShowError("Enter a meeting name on one line."); return; }
        saving = true;
        RefreshDetails();
        try
        {
            string? overrideTitle = title.Length == 0 ? null : title == original.Title ? original.CustomTitle : title;
            await model.SaveMeetingLibraryAsync(row, overrideTitle, [.. tags]);
            model.SetInfo("Meeting details saved.");
            Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { ShowError("Could not save meeting details. Check the meeting folder and try again."); }
        finally { saving = false; RefreshDetails(); }
    }

    private void CloseClick(object? sender, RoutedEventArgs e) { if (!saving) Close(); }

    private async void CopyClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await copy(this.FindControl<TextBox>("MeetingDetailsText")!.Text ?? "");
            model.SetInfo("Meeting details copied.");
        }
        catch (Exception) { model.SetError("Cannot copy details. Select the text and press Ctrl+C."); }
    }
}
