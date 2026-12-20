using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Tandem;

/// <summary>Galeria widżetów (tryb układania telefonu po lewej): podgląd, „Dodaj” albo „Na telefonie”; usunięte ikonki do przywrócenia.</summary>
public partial class PhoneLayoutPage : UserControl
{
    private PhoneView? _phone;
    private Config? _config;
    private Func<MusicState>? _music;

    public PhoneLayoutPage() => InitializeComponent();

    public void Init(PhoneView phone, Config config, Func<MusicState> music)
    {
        _phone = phone;
        _config = config;
        _music = music;
    }

    public void Refresh()
    {
        if (_phone is null || _config is null) return;
        WidgetsGrid.Children.Clear();
        foreach (var (key, name, desc) in PhoneWidgets.All)
        {
            FrameworkElement preview = key switch
            {
                "battery" => PhoneWidgets.Battery(75),
                "photo" => PhoneWidgets.Photo(null),
                _ => PhoneWidgets.Music(_music?.Invoke() ?? new MusicState("iphone", "", "", false, null, ""), null, 178),
            };
            preview.IsHitTestVisible = false;
            bool onPhone = _config.PhoneWidgets.Contains(key);
            var card = new StackPanel { Margin = new Thickness(0, 0, 18, 0) };
            card.Children.Add(new Border
            {
                Height = 138, CornerRadius = new CornerRadius(16), Background = (Brush)FindResource("BgControlBrush"),
                Child = new Viewbox { Stretch = Stretch.None, Child = preview, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            });
            var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            FrameworkElement action;
            if (onPhone)
                action = new TextBlock { Text = "Na telefonie", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("InkMutedBrush"),
                    VerticalAlignment = VerticalAlignment.Center };
            else
            {
                var add = new Button { Style = (Style)FindResource("PrimaryButton"), Height = 36, MinWidth = 0, Padding = new Thickness(14, 0, 14, 0), FontSize = 13 };
                add.Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = "\uE710", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12, Margin = new Thickness(0, 0, 6, 0),
                            VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = "Dodaj" },
                    },
                };
                System.Windows.Automation.AutomationProperties.SetName(add, "Dodaj: " + name);
                add.Click += (_, _) => { _phone.Add(key, isWidget: true); Refresh(); };
                action = add;
            }
            DockPanel.SetDock(action, Dock.Right);
            row.Children.Add(action);
            var label = new StackPanel();
            label.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            label.Children.Add(new TextBlock { Text = desc, FontSize = 13, Foreground = (Brush)FindResource("InkMutedBrush") });
            row.Children.Add(label);
            card.Children.Add(row);
            WidgetsGrid.Children.Add(card);
        }

        AppsPanel.Children.Clear();
        foreach (var (key, name) in PhoneWidgets.Apps.Where(a => !_config.PhoneHomeApps.Contains(a.Key)))
        {
            var add = new Button { Height = 48, Margin = new Thickness(0, 0, 10, 10), Padding = new Thickness(6, 0, 16, 0), BorderThickness = new Thickness(0) };
            add.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new Image { Source = PhoneWidgets.Icon(key), Width = 36, Height = 36, Margin = new Thickness(0, 0, 10, 0) },
                    new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold },
                    new TextBlock { Text = "  +", VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("InkMutedBrush") },
                },
            };
            add.ToolTip = "Dodaj z powrotem na telefon";
            add.Click += (_, _) => { _phone.Add(key, isWidget: false); Refresh(); };
            AppsPanel.Children.Add(add);
        }
        AppsSection.Visibility = AppsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
