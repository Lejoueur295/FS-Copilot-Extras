namespace FsCopilot.Views;

using System.IO;
using Avalonia.Automation;
using Avalonia.Threading;
using Simulation;
using Splat;

/// <summary>In the Crew tab: the ready check and the checklist everybody shares.</summary>
public partial class CrewToolsPanel : UserControl
{
    private readonly List<(Checklist.Line Line, CheckBox Box)> _boxes = [];
    private IReadOnlyList<Checklist.Section> _shown = [];
    private bool _showing;

    public CrewToolsPanel()
    {
        InitializeComponent();
        if (Locator.Current.GetService<ReadyCheck>() is { } ready) Bind(ready);
        if (Locator.Current.GetService<Checklist>() is { } list) Bind(list);
    }

    internal void Bind(ReadyCheck ready)
    {
        WhatBox.SelectedIndex = 0;
        AskButton.Click += (_, _) => ready.Ask((WhatBox.SelectedItem as ComboBoxItem)?.Content as string ?? "pushback");
        YesButton.Click += (_, _) => ready.Answer(true);
        NoButton.Click += (_, _) => ready.Answer(false);
        StopButton.Click += (_, _) => ready.Stop();
        Show(ready);
        ready.Changed += () => Dispatcher.UIThread.Post(() => Show(ready));
    }

    private void Show(ReadyCheck ready)
    {
        var what = ready.What;
        AskRow.IsVisible = what.Length == 0 && ready.MayAnswer;
        AnswerRow.IsVisible = what.Length > 0 && ready.MayAnswer;
        YesButton.IsEnabled = ready.Mine != true;
        NoButton.IsEnabled = ready.Mine != false;
        ReadyText.Text = what.Length == 0 ? "Ask everybody aboard whether they are ready. You all hear it when they are."
            : ready.AllReady ? $"Everybody is ready for {what}."
            : $"Ready for {what}? " + string.Join(", ", ready.Others.Select(o => $"{o.Name}: {o.Ready switch { true => "ready", false => "not yet", _ => "…" }}"));
    }

    internal void Bind(Checklist list)
    {
        var files = Checklist.Files();
        void Fill() { var was = FileBox.SelectedIndex; files = Checklist.Files(); FileBox.ItemsSource = files.Select(f => f.Name).ToArray(); FileBox.SelectedIndex = files.Count == 0 ? -1 : Math.Clamp(was, 0, files.Count - 1); }
        Fill();
        FileBox.DropDownOpened += (_, _) => Fill();
        ListButton.Click += (_, _) =>
        {
            if (FileBox.SelectedIndex < 0 || FileBox.SelectedIndex >= files.Count) return;
            var (name, path) = files[FileBox.SelectedIndex];
            try { if (!list.Choose(name, File.ReadAllText(path))) ListNote.Text = $"{name} is empty or too long."; }
            catch (IOException e) { ListNote.Text = e.Message; }
        };
        SectionBox.SelectionChanged += (_, _) => { if (!_showing) Show(list, again: true); };
        Show(list);
        list.Changed += () => Dispatcher.UIThread.Post(() => Show(list));
    }

    private void Show(Checklist list, bool again = false)
    {
        _showing = true;
        try
        {
            var sections = list.Sections;
            ListButton.IsEnabled = list.MayTick && FileBox.ItemCount > 0;
            SectionBox.IsVisible = sections.Count > 0;
            ListNote.Text = sections.Count == 0 ? "Everybody aboard sees the same list and who ticked what. Your own lists go in the folder Checklists next to the app."
                : $"In use: {list.Name}. \"Use for everybody\" starts the one below, with nothing ticked.";
            if (!ReferenceEquals(sections, _shown))
            {
                _shown = sections; again = true;
                SectionBox.ItemsSource = sections.Select(s => s.Name).ToArray();
                SectionBox.SelectedIndex = sections.Count > 0 ? 0 : -1;
            }
            if (again)
            {
                _boxes.Clear(); Lines.Children.Clear();
                if (SectionBox.SelectedIndex is var i and >= 0 && i < sections.Count)
                    foreach (var line in sections[i].Lines)
                    {
                        var box = new CheckBox();
                        box.IsCheckedChanged += (_, _) => { if (!_showing) list.Tick(line.At, box.IsChecked == true); };
                        _boxes.Add((line, box));
                        Lines.Children.Add(box);
                    }
            }
            foreach (var (line, box) in _boxes)
            {
                var by = list.TickedBy(line.At);
                box.IsChecked = by is not null;
                box.IsEnabled = list.MayTick;
                var text = line.What + (line.Value.Length > 0 ? $" … {line.Value}" : "") + (line.Who.Length > 0 ? $" ({line.Who})" : "") + (by is not null ? $"  ✓ {list.Who(by)}" : "");
                box.Content = text;
                AutomationProperties.SetName(box, text);
            }
        }
        finally { _showing = false; }
    }
}
