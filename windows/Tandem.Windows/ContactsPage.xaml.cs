using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Tandem;

/// <summary>
/// Kontakty z iPhone'a (tylko do odczytu): wyszukiwarka, szczegóły, kopiowanie numerów i adresów.
/// Telefon wysyła całą listę naraz (tekst, bez zdjęć – to kilkaset KB nawet przy tysiącach wpisów).
/// </summary>
public partial class ContactsPage : UserControl
{
    private List<ContactRow> _all = [];
    private bool _loaded;
    private bool _loading;
    private string? _lastError;

    public ContactsPage()
    {
        InitializeComponent();
        UpdateChrome();
    }

    private static PhoneLink? Link => (Application.Current as App)?.PhoneLink;

    public void Activate()
    {
        if (!_loaded && !_loading) _ = LoadAsync();
        else UpdateChrome();
        SearchBox.Focus();
    }

    public void OnConnectionChanged()
    {
        if (Link?.Connected == true && IsVisible && (!_loaded || _lastError is not null)) _ = LoadAsync();
        else UpdateChrome();
    }

    private async Task LoadAsync()
    {
        var link = Link;
        if (_loading || link is null) return;
        if (!link.Connected)
        {
            UpdateChrome();
            return;
        }
        _loading = true;
        UpdateChrome();
        try
        {
            var result = await link.RequestAsync("contacts.list", timeout: TimeSpan.FromSeconds(60));
            var list = result.Deserialize<PhoneContactList>(PhoneCameraState.Json) ?? new PhoneContactList();
            var culture = CultureInfo.GetCultureInfo("pl-PL");
            _all = list.Items.Select(c => new ContactRow(c))
                .OrderBy(r => r.DisplayName, StringComparer.Create(culture, CompareOptions.IgnoreCase))
                .ToList();
            _loaded = true;
            _lastError = null;
            ApplyFilter();
        }
        catch (PhoneLinkException ex)
        {
            _lastError = ex.Code;
        }
        finally
        {
            _loading = false;
            UpdateChrome();
        }
    }

    private void ApplyFilter()
    {
        var query = Fold(SearchBox.Text.Trim());
        var digits = new string(SearchBox.Text.Where(char.IsDigit).ToArray());
        var selected = ContactsList.SelectedItem as ContactRow;
        var rows = query.Length == 0 ? _all : _all.Where(r => r.Matches(query, digits)).ToList();
        ContactsList.ItemsSource = rows;
        if (selected is not null && rows.Contains(selected)) ContactsList.SelectedItem = selected;
        else if (rows.Count > 0 && query.Length > 0) ContactsList.SelectedIndex = 0;
        ShowDetails(ContactsList.SelectedItem as ContactRow);
    }

    /// <summary>Małe litery bez polskich znaków: "łódź" == "lodz".</summary>
    internal static string Fold(string text)
    {
        var normalized = text.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString();
    }

    private void UpdateChrome()
    {
        bool connected = Link?.Connected == true;
        CountText.Text = _loaded
            ? $"{_all.Count} {Plural(_all.Count)}" + (connected ? "" : " · iPhone rozłączony")
            : connected ? "Kontakty z iPhone'a" : "iPhone niepołączony";

        string? title = null, text = null, icon = "";
        bool button = true;
        if (!_loaded || _all.Count == 0)
        {
            if (!connected && !_loaded)
            {
                (title, text, icon) = ("Otwórz Tandem na iPhonie",
                    "Kontakty działają, gdy aplikacja Tandem jest otwarta na telefonie w tej samej sieci Wi-Fi.", "");
                button = false;
            }
            else if (_loading)
            {
                (title, text) = ("Wczytuję kontakty…", "Chwileczkę.");
                button = false;
            }
            else if (_lastError == "contacts-denied")
                (title, text, icon) = ("Brak dostępu do kontaktów",
                    "Na iPhonie: Ustawienia → Tandem → Kontakty → „Pełny dostęp”. Potem kliknij „Spróbuj ponownie”.", "");
            else if (_lastError is not null)
                (title, text) = ("Nie udało się wczytać kontaktów", "iPhone nie odpowiedział. Upewnij się, że Tandem jest otwarty na telefonie.");
            else if (_loaded)
                (title, text) = ("Brak kontaktów", "Na iPhonie nie ma żadnych kontaktów.");
        }
        EmptyState.Visibility = title is null ? Visibility.Collapsed : Visibility.Visible;
        ContactsContent.Visibility = title is null ? Visibility.Visible : Visibility.Hidden;
        if (title is not null)
        {
            EmptyTitle.Text = title;
            EmptyText.Text = text;
            EmptyIcon.Text = icon;
            EmptyButton.Visibility = button ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static string Plural(int n)
    {
        int last = n % 10, lastTwo = n % 100;
        return n == 1 ? "kontakt" : last is >= 2 and <= 4 && lastTwo is < 12 or > 14 ? "kontakty" : "kontaktów";
    }

    private void ShowDetails(ContactRow? row)
    {
        Details.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        NoSelection.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;
        if (row is null) return;
        DetailInitials.Text = row.Initials;
        DetailName.Text = row.DisplayName;
        DetailOrg.Text = row.Contact.Org;
        DetailOrg.Visibility = string.IsNullOrEmpty(row.Contact.Org) || row.Contact.Org == row.DisplayName
            ? Visibility.Collapsed : Visibility.Visible;
        DetailValues.ItemsSource = row.Values;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_loaded) ApplyFilter();
    }

    private void Contacts_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetails(ContactsList.SelectedItem as ContactRow);

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void CopyValue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string value }) return;
        ClipboardService.Copy(value);
        (Window.GetWindow(this) as SettingsWindow)?.ShowToast("Skopiowano " + value);
    }

    private void ActionValue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ContactValue { IsEmail: true } v }) return;
        try
        {
            Process.Start(new ProcessStartInfo("mailto:" + v.Value) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            (Window.GetWindow(this) as SettingsWindow)?.ShowToast("Brak programu pocztowego");
        }
    }

    // ---------------------------------------------------------------- wiersze

    public sealed class ContactRow
    {
        public PhoneContact Contact { get; }
        public string DisplayName { get; }
        public string Initials { get; }
        public string Subtitle { get; }
        public Visibility SubtitleVisibility => Subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public List<ContactValue> Values { get; }
        private readonly string _search;
        private readonly string _digits;

        public ContactRow(PhoneContact c)
        {
            Contact = c;
            DisplayName = !string.IsNullOrWhiteSpace(c.Name) ? c.Name.Trim()
                : !string.IsNullOrWhiteSpace(c.Org) ? c.Org.Trim()
                : c.Phones.FirstOrDefault()?.Value ?? c.Emails.FirstOrDefault()?.Value ?? "Bez nazwy";
            var words = DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetter(w[0])).ToList();
            Initials = words.Count switch
            {
                0 => "#",
                1 => words[0][..1].ToUpper(),
                _ => (words[0][..1] + words[^1][..1]).ToUpper(),
            };
            Subtitle = c.Phones.FirstOrDefault()?.Value ?? c.Emails.FirstOrDefault()?.Value ?? "";
            Values = c.Phones.Select(p => new ContactValue(p.Label, p.Value, false))
                .Concat(c.Emails.Select(m => new ContactValue(m.Label, m.Value, true))).ToList();
            _search = Fold(string.Join(" ", new[] { c.Name, c.Org }.Concat(c.Emails.Select(e => e.Value))));
            _digits = string.Concat(c.Phones.Select(p => new string(p.Value.Where(char.IsDigit).ToArray()) + " "));
        }

        public bool Matches(string query, string digits) =>
            _search.Contains(query) || (digits.Length >= 3 && _digits.Contains(digits));
    }

    public sealed class ContactValue(string label, string value, bool isEmail)
    {
        public string Label { get; } = string.IsNullOrWhiteSpace(label) ? (isEmail ? "e-mail" : "telefon") : label;
        public string Value { get; } = value;
        public bool IsEmail { get; } = isEmail;
        public string Glyph => IsEmail ? "" : "";
        public string ActionGlyph => "";
        public string ActionTip => "Napisz e-mail";
        public Visibility ActionVisibility => IsEmail ? Visibility.Visible : Visibility.Collapsed;
    }
}
