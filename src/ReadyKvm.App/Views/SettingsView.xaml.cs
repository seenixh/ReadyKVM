using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ReadyKvm.Windows.Updates;

namespace ReadyKvm.App.Views;

/// <summary>
/// The Settings page: its cards scroll on the right, and beside them is a list of the cards that follows the scrolling
/// and goes to the one clicked, under a search box that finds a setting by the words on it or in its description.
/// </summary>
public partial class SettingsView : UserControl
{
    /// <summary>The list beside the cards, and the room the cards need beside it: narrower, the list makes way.</summary>
    private const double IndexWidth = 196, CardsRoom = 480;

    /// <summary>How far into the page a section's title has to be scrolled to count as the one showing.</summary>
    private const double ShowingFrom = 24;

    /// <summary>The page on screen, if it is; and a card to scroll to once the page shows.</summary>
    private static SettingsView? _shown;
    private static string? _pending;

    /// <summary>The page's sections, in order.</summary>
    private readonly List<Entry> _sections = new();

    /// <summary>
    /// The section last chosen in the list, and where that scrolled to: it stays chosen while the page is still
    /// there, even for a short section near the end that can't scroll up to the top.
    /// </summary>
    private Entry? _goal;
    private double _goalOffset;

    /// <summary>The list's selection is being set to follow the page, not chosen.</summary>
    private bool _syncing;

    private Window? _window;
    private UpdatesModel? _updates;
    private (AdornerLayer Layer, Adorner Adorner)? _flash;
    private Style? _sectionStyle, _lineStyle, _headingStyle, _titleStyle;

    public SettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _shown = this;
            BuildSections();
            ShowSections();
            FitIndex();
            _window = Window.GetWindow(this);
            if (_window != null) _window.PreviewKeyDown += Window_PreviewKeyDown;
            AttachUpdates();
            if (_pending != null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ShowPending);
        };
        Unloaded += (_, _) =>
        {
            if (_shown == this) _shown = null;
            if (_window != null) _window.PreviewKeyDown -= Window_PreviewKeyDown;
            _window = null;
        };
        SizeChanged += (_, _) => FitIndex();
    }

    /// <summary>Scrolls the page to one of its cards (by name, such as "UpdatesCard"): now if it's showing, or when it does.</summary>
    public static void ShowCard(string name)
    {
        _pending = name;
        if (_shown is { IsLoaded: true } view) view.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, view.ShowPending);
    }

    private void ShowPending()
    {
        if (_pending == null) return;
        var name = _pending;
        _pending = null;
        if (FindName(name) is not FrameworkElement card) return;
        Scroller.UpdateLayout();
        var offset = Math.Max(0, TopOf(card));
        Scroller.ScrollToVerticalOffset(offset);
        _goal = _sections.FirstOrDefault(s => s.Target == card);
        _goalOffset = Math.Min(offset, Scroller.ScrollableHeight);
    }

    /// <summary>A line in the list: a section, or a setting the search found.</summary>
    public sealed class Entry
    {
        public Entry(string title, FrameworkElement target, FrameworkElement? flash = null)
        {
            Title = title;
            Target = target;
            FlashTarget = flash ?? target;
        }

        public string Title { get; }
        public string? Hint { get; init; }
        public string? Tip { get; init; }

        /// <summary>A part of a section, listed under it (none on this page so far; the list's look has room for them).</summary>
        public bool IsPart { get; init; }

        /// <summary>A setting the search found: going to it lights it up for a moment.</summary>
        public bool IsResult { get; init; }

        /// <summary>What the page scrolls to, and what lights up.</summary>
        public FrameworkElement Target { get; }
        public FrameworkElement FlashTarget { get; }
    }

    // ------------------------------------------------------------------ the list of sections

    private void BuildSections()
    {
        _sectionStyle = (Style)FindResource("SectionTitle");
        _lineStyle = (Style)FindResource("SettingLine");
        _headingStyle = (Style)FindResource("SmallHeading");
        _titleStyle = (Style)FindResource("CardTitle");
        // Once: the main window keeps this page while other pages show, and the list holds these entries
        if (_sections.Count > 0) return;
        foreach (var card in Cards.Children.OfType<Border>())
        {
            if (Descendants(card).OfType<TextBlock>().FirstOrDefault(t => t.Style == _sectionStyle) is { } title)
                _sections.Add(new Entry(title.Text, card));
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    private void ShowSections()
    {
        _syncing = true;
        Index.ItemsSource = _sections;
        _syncing = false;
        AutomationProperties.SetName(Index, "Settings sections");
        NoResults.Visibility = Visibility.Collapsed;
        SyncIndex();
    }

    private bool Searching => SearchBox.Text.Trim().Length > 0;

    /// <summary>How far down the cards an element is.</summary>
    private double TopOf(FrameworkElement element) => element.TranslatePoint(new Point(0, 0), Cards).Y;

    private void Scroller_ScrollChanged(object sender, ScrollChangedEventArgs e) => SyncIndex();

    /// <summary>Chooses the section showing at the top of the page in the list (the last one, at the very end).</summary>
    private void SyncIndex()
    {
        if (Searching || _sections.Count == 0 || !IsLoaded) return;
        double offset = Scroller.VerticalOffset;
        Entry current;
        if (_goal != null && Math.Abs(offset - _goalOffset) < 1) current = _goal;
        else
        {
            _goal = null;
            if (Scroller.ScrollableHeight > 0 && offset >= Scroller.ScrollableHeight - 1) current = _sections[^1];
            else
            {
                current = _sections[0];
                foreach (var entry in _sections)
                {
                    if (TopOf(entry.Target) > offset + ShowingFrom) break;
                    current = entry;
                }
            }
        }
        if (Index.SelectedItem == current) return;
        _syncing = true;
        Index.SelectedItem = current;
        Index.ScrollIntoView(current);
        _syncing = false;
    }

    /// <summary>Narrow, the cards need the room: the list and its search box make way until it's wider again.</summary>
    private void FitIndex()
    {
        bool room = ActualWidth >= IndexWidth + CardsRoom;
        IndexPanel.Visibility = room ? Visibility.Visible : Visibility.Collapsed;
        IndexColumn.Width = new GridLength(room ? IndexWidth : 0);
    }

    /// <summary>Scrolls the page to a section or a setting found; a setting found lights up for a moment.</summary>
    private void GoTo(Entry entry)
    {
        Scroller.UpdateLayout();
        bool heading = !entry.IsResult || entry.Target is Border;
        // A section goes to the top; a setting goes a little way down, with what's above it in view
        double offset = Math.Max(0, TopOf(entry.Target) - (heading ? 0 : 96));
        _goal = entry.IsResult ? null : entry;
        _goalOffset = Math.Min(offset, Scroller.ScrollableHeight);
        Scroller.ScrollToVerticalOffset(offset);
        if (entry.IsResult) Flash(entry.FlashTarget);
    }

    private void IndexItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: Entry entry }) GoTo(entry);
    }

    /// <summary>The arrow keys go through the list, and the page follows; a click goes there when the button comes up.</summary>
    private void Index_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Mouse.LeftButton == MouseButtonState.Pressed) return;
        if (Index.SelectedItem is Entry entry) GoTo(entry);
    }

    private void Index_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Up && Index.SelectedIndex <= 0 && Searching)
        {
            SearchBox.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Searching)
        {
            SearchBox.Clear();
            SearchBox.Focus();
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Space && Index.SelectedItem is Entry entry)
        {
            GoTo(entry);
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------------ search

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && IsVisible && IndexPanel.IsVisible)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when SearchBox.Text.Length > 0:
                SearchBox.Clear();
                e.Handled = true;
                break;
            case Key.Enter when Searching && Index.Items.Count > 0:
                GoTo((Entry)(Index.SelectedItem ?? Index.Items[0]));
                e.Handled = true;
                break;
            case Key.Down when Index.Items.Count > 0:
                // Into the list: the first setting found, or the section showing
                if (Searching || Index.SelectedIndex < 0) Index.SelectedIndex = 0;
                (Index.ItemContainerGenerator.ContainerFromIndex(Index.SelectedIndex) as ListBoxItem)?.Focus();
                e.Handled = true;
                break;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool typed = SearchBox.Text.Length > 0;
        SearchHint.Visibility = typed ? Visibility.Collapsed : Visibility.Visible;
        ClearSearch.Visibility = typed ? Visibility.Visible : Visibility.Collapsed;
        if (!Searching)
        {
            ShowSections();
            return;
        }
        var found = Find(SearchBox.Text);
        _syncing = true;
        Index.ItemsSource = found;
        Index.SelectedItem = null;
        _syncing = false;
        AutomationProperties.SetName(Index, "Settings found");
        NoResults.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private enum Kind { Title, Setting, Text }

    /// <summary>
    /// Something on the page the search can find: a section title or a heading in a card, a setting (a switch line, a
    /// button, or a labeled row), or a line of text (a description, or a status).
    /// </summary>
    private sealed class Findable
    {
        public required Kind Kind { get; init; }
        public required string Label { get; init; }
        public string? Path { get; init; }
        public required FrameworkElement Target { get; init; }
        public FrameworkElement? Flash { get; init; }
        public List<string> More { get; } = new();

        /// <summary>Text that isn't about a setting: its label only names its part of the page, like the path.</summary>
        public bool LabelIsPlace { get; init; }
    }

    /// <summary>Where the walk through a card is: its section and heading, and the setting a description below would be about.</summary>
    private sealed class Walk
    {
        public required Border Card { get; init; }
        public string Section = "";
        public string? Part;
        public Findable? Last;
        public Findable? Row;
        public readonly List<Findable> Found = new();
        public string Path => Part == null ? Section : $"{Section} › {Part}";
    }

    /// <summary>Everything on the page the search can find, in order. Read afresh each time, since statuses change.</summary>
    private List<Findable> Findables()
    {
        var all = new List<Findable>();
        foreach (var card in Cards.Children.OfType<Border>())
        {
            if (!card.IsVisible) continue;
            var walk = new Walk { Card = card };
            Collect(card.Child, walk);
            all.AddRange(walk.Found);
        }
        return all;
    }

    private void Collect(object? node, Walk w)
    {
        switch (node)
        {
            case FrameworkElement { IsVisible: false }:
                return;
            case TextBlock t when t.Style == _sectionStyle:
                w.Section = t.Text;
                w.Part = null;
                w.Last = null;
                w.Found.Add(new Findable { Kind = Kind.Title, Label = t.Text, Target = w.Card, Flash = t });
                return;
            case TextBlock t when t.Style == _headingStyle:
                w.Part = t.Text;
                w.Last = null;
                w.Found.Add(new Findable { Kind = Kind.Title, Label = t.Text, Path = w.Section, Target = t });
                return;
            case Grid g when g.Style == _lineStyle:
                CollectLine(g, w);
                return;
            case CheckBox c:
                Add(w, new Findable { Kind = Kind.Setting, Label = TextOf(c.Content), Path = w.Path, Target = c }, c);
                return;
            case Button b:
                Add(w, new Findable { Kind = Kind.Setting, Label = TextOf(b.Content), Path = w.Path, Target = b }, b);
                return;
            case TextBlock t when IsGlyph(t):
                return;
            case TextBlock t:
                // A description says more about the setting above it (it's indented under it); other text stands
                // for its part of the page: in a row, the row's setting, or else the heading or section
                bool about = t.Margin.Left > 0 && w.Last != null;
                var owner = about ? w.Last : w.Row;
                foreach (var line in LinesOf(t))
                {
                    w.Found.Add(new Findable
                    {
                        Kind = Kind.Text, Label = owner?.Label ?? w.Part ?? w.Section, Path = w.Path,
                        Target = owner?.Target ?? t, More = { line }, LabelIsPlace = owner == null,
                    });
                }
                return;
            case Panel p when RowLabel(p) is { } label:
                var row = new Findable { Kind = Kind.Setting, Label = label.Text, Path = w.Path, Target = p };
                Add(w, row, null);
                var outer = w.Row;
                w.Row = row;
                foreach (var child in p.Children.OfType<FrameworkElement>().Skip(1))
                {
                    switch (child)
                    {
                        case Button button:
                            row.More.Add(TextOf(button.Content));
                            AddWords(row, button);
                            break;
                        case TextBlock value:
                            row.More.AddRange(LinesOf(value));
                            break;
                        case Panel inner:
                            Collect(inner, w);
                            break;
                        default:
                            AddWords(row, child);
                            break;
                    }
                }
                w.Row = outer;
                return;
            case Panel p:
                foreach (var child in p.Children) Collect(child, w);
                return;
            case Decorator d:
                Collect(d.Child, w);
                return;
        }
    }

    /// <summary>
    /// A switch line: found by its title, and by everything else on it (its description, its status, the keys of a
    /// shortcut and what they do).
    /// </summary>
    private void CollectLine(Grid line, Walk w)
    {
        var title = Descendants(line).OfType<TextBlock>().FirstOrDefault(t => t.Style == _titleStyle);
        if (title == null)
        {
            foreach (var child in line.Children) Collect(child, w);
            return;
        }
        var found = new Findable { Kind = Kind.Setting, Label = title.Text, Path = w.Path, Target = line };
        Gather(line, found, title);
        Add(w, found, null);
    }

    private void Gather(object? node, Findable found, TextBlock title)
    {
        switch (node)
        {
            case FrameworkElement { IsVisible: false }:
                return;
            case TextBlock t when t == title || IsGlyph(t):
                return;
            case TextBlock t:
                found.More.AddRange(LinesOf(t));
                return;
            case CheckBox c:
                AddWords(found, c);
                return;
            case Button b:
                found.More.Add(TextOf(b.Content));
                AddWords(found, b);
                return;
            case StackPanel { Orientation: Orientation.Horizontal } keys when keys.Children.Count > 0 && keys.Children.OfType<Border>().Count() == keys.Children.Count:
                // The keys of a shortcut, as one: "Ctrl + Alt + Home"
                found.More.Add(string.Join(" + ", keys.Children.OfType<Border>().Select(k => TextOf(k.Child))));
                return;
            case Panel p:
                foreach (var child in p.Children) Gather(child, found, title);
                return;
            case Decorator d:
                Gather(d.Child, found, title);
                return;
        }
    }

    private static void Add(Walk w, Findable found, FrameworkElement? words)
    {
        if (found.Label.Length == 0) return;
        if (words != null) AddWords(found, words);
        w.Found.Add(found);
        w.Last = found;
    }

    /// <summary>A control's tooltip and spoken name, which can say more than its label.</summary>
    private static void AddWords(Findable found, FrameworkElement element)
    {
        if (element.ToolTip is string tip) found.More.Add(tip);
        var name = AutomationProperties.GetName(element);
        if (!string.IsNullOrEmpty(name) && name != found.Label) found.More.Add(name);
    }

    /// <summary>A row of the page: a plain label (no style of its own) of a set width on the left, and its setting after it.</summary>
    private static TextBlock? RowLabel(Panel panel) =>
        panel is DockPanel or StackPanel { Orientation: Orientation.Horizontal } && panel.Children.Count > 1
        && panel.Children[0] is TextBlock label && label.ReadLocalValue(StyleProperty) == DependencyProperty.UnsetValue
        && !double.IsNaN(label.Width) && label.Text.Length > 0
            ? label
            : null;

    /// <summary>An icon (a character of the icon font), which says nothing to search for.</summary>
    private static bool IsGlyph(TextBlock t) => t.Text.Length == 1 && t.Text[0] is >= '' and <= '';

    /// <summary>The words on a button or a key: its text, or the texts in it (without its icon).</summary>
    private static string TextOf(object? content) => content switch
    {
        string s => s,
        TextBlock t => IsGlyph(t) ? "" : t.Text,
        Panel p => string.Join(" ", p.Children.OfType<TextBlock>().Where(t => !IsGlyph(t)).Select(t => t.Text)),
        _ => "",
    };

    /// <summary>A text block's lines, with its runs put together.</summary>
    private static IEnumerable<string> LinesOf(TextBlock t)
    {
        var text = new StringBuilder();
        if (t.Inlines.Count == 0) text.Append(t.Text);
        foreach (var inline in t.Inlines)
        {
            if (inline is LineBreak) text.Append('\n');
            else if (inline is Run run) text.Append(run.Text);
            else text.Append(new TextRange(inline.ContentStart, inline.ContentEnd).Text);
        }
        return text.ToString().Split('\n').Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"\s{2,}", " · ").Trim(' ', '·'))
            .Where(l => l.Length > 0);
    }

    /// <summary>
    /// The settings that have every word typed, the best first: section titles and headings, then settings named by
    /// the words as typed, then by the words in any order, then by the words and their section, then by the rest of
    /// their words (descriptions, keys, tooltips), then by other text. The section's name alone doesn't find a setting:
    /// the section is found.
    /// </summary>
    private List<Entry> Find(string query)
    {
        var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string phrase = string.Join(' ', words);
        var ranked = new List<(int Rank, int Order, Entry Entry)>();
        var places = new HashSet<FrameworkElement>();
        int order = 0;
        foreach (var f in Findables())
        {
            order++;
            string label = f.LabelIsPlace ? "" : f.Label.ToLowerInvariant(), path = (f.Path ?? "").ToLowerInvariant();
            bool inLabel = words.All(label.Contains);
            int rank;
            string? said = null;
            switch (f.Kind)
            {
                case Kind.Title when inLabel:
                    rank = 0;
                    break;
                case Kind.Setting when label.Contains(phrase):
                    rank = 1;
                    break;
                case Kind.Setting when inLabel:
                    rank = 2;
                    break;
                case Kind.Setting when words.All(w => label.Contains(w) || path.Contains(w)) && words.Any(label.Contains):
                    rank = 3;
                    break;
                case Kind.Setting or Kind.Text:
                    // Every word somewhere in it, one at least in its own words; of its other words, the line with
                    // the most of the words looked for is said (the shortest of those)
                    string more = string.Join(' ', f.More).ToLowerInvariant();
                    if (!words.All(w => label.Contains(w) || path.Contains(w) || more.Contains(w))) continue;
                    if (!words.Any(w => label.Contains(w) || more.Contains(w))) continue;
                    var missing = words.Where(w => !label.Contains(w) && !path.Contains(w)).ToList();
                    if (missing.Count > 0)
                    {
                        said = f.More
                            .Select(m => (Text: m, Count: missing.Count(w => m.Contains(w, StringComparison.OrdinalIgnoreCase))))
                            .Where(m => m.Count > 0)
                            .OrderByDescending(m => m.Count).ThenBy(m => m.Text.Length)
                            .Select(m => m.Text)
                            .FirstOrDefault();
                    }
                    rank = f.Kind == Kind.Setting ? 4 : 5;
                    break;
                default:
                    continue;
            }
            var entry = new Entry(f.Label, f.Target, f.Flash)
            {
                IsResult = true,
                Hint = f.Kind == Kind.Title
                    ? f.Path
                    : said == null ? f.Path : f.Kind == Kind.Setting && said.Length <= 40 ? $"{f.Path} · {said}" : Snippet(said, words),
                Tip = f.Label,
            };
            ranked.Add((rank, order, entry));
        }
        // One line for each place on the page, the best reason it was found
        var results = new List<Entry>();
        foreach (var (_, _, entry) in ranked.OrderBy(r => r.Rank).ThenBy(r => r.Order))
            if (places.Add(entry.FlashTarget) && results.Count < 60) results.Add(entry);
        return results;
    }

    /// <summary>A few words of a long text around the first word looked for.</summary>
    private static string Snippet(string text, string[] words)
    {
        int at = words.Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        int start = at <= 30 ? 0 : text.LastIndexOf(' ', at - 24) + 1;
        string part = text[start..];
        if (part.Length > 110)
        {
            int cut = part.LastIndexOf(' ', 110);
            part = part[..(cut > 40 ? cut : 110)] + "…";
        }
        return (start > 0 ? "…" : "") + part;
    }

    // ------------------------------------------------------------------ lighting up what the search went to

    private void Flash(FrameworkElement element)
    {
        if (_flash is { } old) old.Layer.Remove(old.Adorner);
        _flash = null;
        var layer = AdornerLayer.GetAdornerLayer(element);
        if (layer == null) return;
        var accent = TryFindResource("AccentFillColorDefaultBrush") is SolidColorBrush brush ? brush.Color : Colors.DodgerBlue;
        var adorner = new FlashAdorner(element, accent) { Opacity = 0 };
        layer.Add(adorner);
        _flash = (layer, adorner);
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.15))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.3))));
        fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.2)), new QuadraticEase()));
        fade.Completed += (_, _) =>
        {
            layer.Remove(adorner);
            if (_flash?.Adorner == adorner) _flash = null;
        };
        adorner.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>A rounded outline in the accent color, faintly filled, around a setting.</summary>
    private sealed class FlashAdorner : Adorner
    {
        private readonly Pen _pen;
        private readonly Brush _fill;

        public FlashAdorner(UIElement element, Color accent) : base(element)
        {
            IsHitTestVisible = false;
            // Brushes of their own in the accent's color: the theme's brush follows the theme, so it can't be frozen
            var line = new SolidColorBrush(accent);
            line.Freeze();
            _pen = new Pen(line, 2);
            _pen.Freeze();
            _fill = new SolidColorBrush(Color.FromArgb(36, accent.R, accent.G, accent.B));
            _fill.Freeze();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var box = new Rect(AdornedElement.RenderSize);
            box.Inflate(8, 5);
            dc.DrawRoundedRectangle(_fill, _pen, box, 6, 6);
        }
    }

    // ------------------------------------------------------------------ the Updates and source code card

    private UpdatesModel? Updates => UpdatesCard.DataContext as UpdatesModel;

    private void AttachUpdates()
    {
        if (ReferenceEquals(Updates, _updates)) return;
        if (_updates != null) _updates.RenderRequested -= OnRenderRequested;
        _updates = Updates;
        if (_updates == null) return;
        _updates.RenderRequested += OnRenderRequested;
        if (_updates.TakePendingRender() is { } file) OnRenderRequested(file);
    }

    private void CheckUpdates_Click(object sender, RoutedEventArgs e) => _ = Updates?.CheckAsync(manual: true);
    private void Install_Click(object sender, RoutedEventArgs e) => _ = Updates?.InstallOrCancelAsync();
    private void Skip_Click(object sender, RoutedEventArgs e) => Updates?.ToggleSkip();
    private void ReleasePage_Click(object sender, RoutedEventArgs e) => UpdatesModel.OpenUrl(Updates?.ReleasePageUrl ?? ProjectLinks.ReleasesUrl);
    private void Repository_Click(object sender, RoutedEventArgs e) => UpdatesModel.OpenUrl(ProjectLinks.RepositoryUrl);
    private void Releases_Click(object sender, RoutedEventArgs e) => UpdatesModel.OpenUrl(ProjectLinks.ReleasesUrl);
    private void Issues_Click(object sender, RoutedEventArgs e) => UpdatesModel.OpenUrl(ProjectLinks.IssuesUrl);

    /// <summary>A test copy's picture of the Updates card (READYKVM_TEST_ACTION=render:file.png), once it's laid out.</summary>
    private void OnRenderRequested(string file)
    {
        if (!IsLoaded) return; // taken when the page is loaded
        _updates?.TakePendingRender();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => RenderTo(UpdatesCard, file));
        });
    }

    private static void RenderTo(FrameworkElement element, string file)
    {
        element.UpdateLayout();
        double width = element.ActualWidth > 0 ? element.ActualWidth : 640, height = element.ActualHeight > 0 ? element.ActualHeight : 900;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var background = element.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.White;
            dc.DrawRectangle(background, null, new Rect(0, 0, width + 24, height + 24));
            dc.DrawRectangle(new VisualBrush(element), null, new Rect(12, 12, width, height));
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width + 24), (int)Math.Ceiling(height + 24), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
