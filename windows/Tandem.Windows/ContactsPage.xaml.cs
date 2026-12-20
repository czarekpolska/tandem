using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tandem;

/// <summary>
/// Kontakty z iPhone'a: wyszukiwarka, grupy liter, zdjęcia, szczegóły, kopiowanie,
/// „Zadzwoń” i „SMS” (iPhone otwiera połączenie / Wiadomości), e-mail z komputera.
/// Telefon wysyła listę tekstem, a zdjęcia osobno (małe JPEG-i, tylko kontaktów, które je mają).
/// </summary>
public partial class ContactsPage : UserControl
{
    private List<ContactRow> _all = [];
    private bool _loaded;
    private bool _loading;
    private string? _lastError;
    private int _generation;

    public ContactsPage()
    {
        InitializeComponent();
        UpdateChrome();
    }

    private static PhoneLink? Link => (Application.Current as App)?.PhoneLink;
    private SettingsWindow? Owner => Window.GetWindow(this) as SettingsWindow;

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
        int generation = ++_generation;
        UpdateChrome();
        try
        {
            var result = await link.RequestAsync("contacts.list", timeout: TimeSpan.FromSeconds(60));
            var list = result.Deserialize<PhoneContactList>(PhoneCameraState.Json) ?? new PhoneContactList();
            var culture = CultureInfo.GetCultureInfo("pl-PL");
            _all = list.Items.Select(c => new ContactRow(c))
                .OrderBy(r => r.SortKey, StringComparer.Create(culture, CompareOptions.IgnoreCase))
                .ToList();
            _loaded = true;
            _lastError = null;
            App.Current.ContactBook.Update(list.Items);
            ApplyFilter();
            _ = LoadPhotosAsync(_all.Where(r => r.Contact.HasImage).ToList(), generation);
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

    /// <summary>Zdjęcia kontaktów porcjami (starsza wersja na iPhonie ich nie zna – zostają inicjały).</summary>
    private async Task LoadPhotosAsync(List<ContactRow> rows, int generation)
    {
        var link = Link;
        if (link is null) return;
        for (int start = 0; start < rows.Count; start += 50)
        {
            if (generation != _generation) return;
            var chunk = rows.Skip(start).Take(50).ToList();
            var ids = new JsonArray(chunk.Select(r => (JsonNode)r.Contact.Id).ToArray());
            try
            {
                await link.RequestAsync("contacts.thumbs", new JsonObject { ["ids"] = ids, ["size"] = 176 },
                    timeout: TimeSpan.FromSeconds(60),
                    onBinary: (index, jpeg) =>
                    {
                        if (index < 0 || index >= chunk.Count || Decode(jpeg) is not { } image) return;
                        var row = chunk[index];
                        Dispatcher.BeginInvoke(() =>
                        {
                            row.Photo = image;
                            if (ContactsList.SelectedItem == row) ShowDetails(row);
                        });
                    });
            }
            catch (PhoneLinkException)
            {
                return;
            }
        }
    }

    private static BitmapSource? Decode(byte[] jpeg)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(jpeg);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException)
        {
            return null;
        }
    }

    private void ApplyFilter()
    {
        var query = Fold(SearchBox.Text.Trim());
        var digits = new string(SearchBox.Text.Where(char.IsDigit).ToArray());
        var selected = ContactsList.SelectedItem as ContactRow;
        var rows = query.Length == 0 ? _all : _all.Where(r => r.Matches(query, digits)).ToList();
        var view = new ListCollectionView(rows);
        if (query.Length == 0) view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ContactRow.Letter)));
        ContactsList.ItemsSource = view;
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

        string? title = null, text = null, icon = "\uE77B";
        bool button = true;
        if (!_loaded || _all.Count == 0)
        {
            if (!connected && !_loaded)
            {
                (title, text, icon) = ("Otwórz Tandem na iPhonie",
                    "Kontakty działają, gdy aplikacja Tandem jest otwarta na telefonie w tej samej sieci Wi-Fi.", "\uE8EA");
                button = false;
            }
            else if (_loading)
            {
                (title, text) = ("Wczytuję kontakty…", "Chwileczkę.");
                button = false;
            }
            else if (_lastError == "contacts-denied")
                (title, text, icon) = ("Brak dostępu do kontaktów",
                    "Na iPhonie: Ustawienia → Tandem → Kontakty → „Pełny dostęp”. Potem kliknij „Spróbuj ponownie”.", "\uE72E");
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
        DetailPhotoBrush.ImageSource = row.Photo;
        DetailPhoto.Visibility = row.Photo is null ? Visibility.Collapsed : Visibility.Visible;
        DetailName.Text = row.DisplayName;
        DetailOrg.Text = row.OrgLine;
        DetailOrg.Visibility = row.OrgLine.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var phones = row.Values.Where(v => !v.IsEmail).ToList();
        var emails = row.Values.Where(v => v.IsEmail).ToList();
        DetailPhones.ItemsSource = phones;
        DetailEmails.ItemsSource = emails;
        PhonesHeader.Visibility = PhonesCard.Visibility = phones.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmailsHeader.Visibility = EmailsCard.Visibility = emails.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailAvatar.Cursor = row.Contact.HasImage ? System.Windows.Input.Cursors.Hand : null;
        DetailAvatar.ToolTip = row.Contact.HasImage ? "Pokaż duże zdjęcie" : null;
        bool hasPhone = row.Contact.Phones.Count > 0;
        CallButton.Visibility = SmsButton.Visibility = hasPhone ? Visibility.Visible : Visibility.Collapsed;
        MailButton.Visibility = row.Contact.Emails.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActionsRow.Visibility = hasPhone || row.Contact.Emails.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_loaded) ApplyFilter();
    }

    private void Contacts_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetails(ContactsList.SelectedItem as ContactRow);

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    // ---------------------------------------------------------------- duże zdjęcie

    private ContactRow? _photoRow;

    /// <summary>Klik w zdjęcie: od razu miniatura (powiększona), a pełne zdjęcie dociąga contacts.photo.</summary>
    private async void DetailPhoto_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ContactsList.SelectedItem is not ContactRow { Contact.HasImage: true } row) return;
        _photoRow = row;
        PhotoViewerImage.Source = row.FullPhoto ?? row.Photo;
        PhotoViewerName.Text = row.DisplayName;
        PhotoViewerStatus.Text = row.FullPhoto is null ? "Wczytuję pełne zdjęcie…" : "";
        PhotoViewer.Visibility = Visibility.Visible;
        PhotoViewer.Focus();
        if (row.FullPhoto is not null) return;

        var link = Link;
        if (link?.Connected != true)
        {
            PhotoViewerStatus.Text = "iPhone rozłączony – pokazuję miniaturę";
            return;
        }
        try
        {
            BitmapSource? image = null;
            await link.RequestAsync("contacts.photo", new JsonObject { ["ids"] = new JsonArray((JsonNode)row.Contact.Id) },
                TimeSpan.FromSeconds(20), onBinary: (_, jpeg) => image = Decode(jpeg));
            if (image is not null) row.FullPhoto = image;
            if (_photoRow != row) return;
            if (image is not null) PhotoViewerImage.Source = image;
            PhotoViewerStatus.Text = image is null ? "Brak pełnego zdjęcia – pokazuję miniaturę" : $"{image.PixelWidth} × {image.PixelHeight}";
        }
        catch (PhoneLinkException ex)
        {
            if (_photoRow == row)
                PhotoViewerStatus.Text = ex.Code == "unknown" ? "Zaktualizuj Tandem na iPhonie, żeby zobaczyć pełne zdjęcie" : ex.Message;
        }
    }

    private void ClosePhoto()
    {
        PhotoViewer.Visibility = Visibility.Collapsed;
        PhotoViewerImage.Source = null;
        _photoRow = null;
    }

    private void PhotoViewer_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Klik w tło zamyka; klik w zdjęcie albo przyciski – nie.
        if (e.OriginalSource == PhotoViewer) ClosePhoto();
    }

    private void PhotoViewer_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            ClosePhoto();
            e.Handled = true;
        }
    }

    private void PhotoClose_Click(object sender, RoutedEventArgs e) => ClosePhoto();

    private void PhotoCopy_Click(object sender, RoutedEventArgs e)
    {
        if (PhotoViewerImage.Source is not BitmapSource image) return;
        try
        {
            Clipboard.SetImage(image);
            Owner?.ShowToast("Skopiowano zdjęcie");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            Owner?.ShowToast("Schowek jest zajęty – spróbuj jeszcze raz");
        }
    }

    private void PhotoSave_Click(object sender, RoutedEventArgs e)
    {
        if (PhotoViewerImage.Source is not BitmapSource image || _photoRow is null) return;
        var name = string.Concat(_photoRow.DisplayName.Split(Path.GetInvalidFileNameChars())).Trim();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Zapisz zdjęcie kontaktu",
            FileName = (name.Length > 0 ? name : "kontakt") + ".jpg",
            Filter = "Obraz JPEG|*.jpg",
            InitialDirectory = App.Current.Config.EffectiveReceiveFolder,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(dialog.FileName);
            encoder.Save(file);
            Owner?.ShowToast("Zapisano " + Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Owner?.ShowToast("Nie udało się zapisać: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- akcje

    private void CopyValue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string value }) return;
        ClipboardService.Copy(value);
        Owner?.ShowToast("Skopiowano " + value);
    }

    private void ActionValue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ContactValue v }) return;
        if (v.IsEmail) OpenMail(v.Value);
        else _ = AskPhoneAsync("phone.call", v.Value);
    }

    private void SmsValue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ContactValue v }) WriteSms(v.Value);
    }

    private void Call_Click(object sender, RoutedEventArgs e)
    {
        if (ContactsList.SelectedItem is ContactRow { Contact.Phones: [var first, ..] }) _ = AskPhoneAsync("phone.call", first.Value);
    }

    private void Sms_Click(object sender, RoutedEventArgs e)
    {
        if (ContactsList.SelectedItem is ContactRow { Contact.Phones: [var first, ..] }) WriteSms(first.Value);
    }

    /// <summary>Gdy SMS-y na PC są włączone, piszemy w Tandem; inaczej iPhone otwiera Wiadomości.</summary>
    private void WriteSms(string number)
    {
        if (App.Current.Config.PhoneMessages && Owner is { } window)
            window.ShowMessages((ContactsList.SelectedItem as ContactRow)?.DisplayName ?? number, number);
        else _ = AskPhoneAsync("phone.sms", number);
    }

    private void Mail_Click(object sender, RoutedEventArgs e)
    {
        if (ContactsList.SelectedItem is ContactRow { Contact.Emails: [var first, ..] }) OpenMail(first.Value);
    }

    private void OpenMail(string address)
    {
        try
        {
            Process.Start(new ProcessStartInfo("mailto:" + address) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Owner?.ShowToast("Brak programu pocztowego");
        }
    }

    /// <summary>iPhone otwiera połączenie albo Wiadomości (iOS pyta o potwierdzenie na telefonie).</summary>
    private async Task AskPhoneAsync(string cmd, string number)
    {
        var link = Link;
        if (link?.Connected != true)
        {
            Owner?.ShowToast("Otwórz Tandem na iPhonie");
            return;
        }
        try
        {
            var name = (ContactsList.SelectedItem as ContactRow)?.DisplayName;
            var reply = await link.RequestAsync(cmd, new JsonObject { ["number"] = number, ["name"] = name }, TimeSpan.FromSeconds(10));
            // Tandem na iPhonie działa w tle: iOS każe najpierw stuknąć powiadomienie.
            bool notified = reply.ValueKind == JsonValueKind.Object
                && reply.TryGetProperty("notified", out var flag) && flag.ValueKind == JsonValueKind.True;
            Owner?.ShowToast(notified ? "Stuknij powiadomienie na iPhonie" : cmd == "phone.call" ? "Potwierdź połączenie na iPhonie" : "Wiadomości otwarte na iPhonie");
        }
        catch (PhoneLinkException ex)
        {
            Owner?.ShowToast(ex.Code == "unknown" ? "Zaktualizuj Tandem na iPhonie" : ex.Message);
        }
    }

    // ---------------------------------------------------------------- wiersze

    public sealed class ContactRow : INotifyPropertyChanged
    {
        public PhoneContact Contact { get; }
        public string DisplayName { get; }
        public string SortKey { get; }
        public string Letter { get; }
        public string Initials { get; }
        public string Subtitle { get; }
        public string OrgLine { get; }
        public Visibility SubtitleVisibility => Subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public List<ContactValue> Values { get; }
        private readonly string _search;
        private readonly string _digits;

        private ImageSource? _photo;
        public ImageSource? Photo
        {
            get => _photo;
            set { _photo = value; Raise(); Raise(nameof(PhotoVisibility)); }
        }
        public Visibility PhotoVisibility => _photo is null ? Visibility.Collapsed : Visibility.Visible;
        /// <summary>Pełne zdjęcie (contacts.photo) – po pierwszym otwarciu podglądu.</summary>
        public BitmapSource? FullPhoto { get; set; }

        public ContactRow(PhoneContact c)
        {
            Contact = c;
            DisplayName = ContactNames.Display(c);
            SortKey = DisplayName;
            var first = Fold(DisplayName).FirstOrDefault(char.IsLetterOrDigit);
            Letter = first == default ? "#" : char.IsLetter(first) ? char.ToUpperInvariant(first).ToString() : "#";
            // Polskie litery mają własne grupy (Ł po L, Ś po S) – tak jak w Kontaktach iPhone'a.
            var raw = DisplayName.TrimStart('"', '\'', '(').FirstOrDefault();
            if (raw != default && "ĄĆĘŁŃÓŚŹŻ".Contains(char.ToUpperInvariant(raw))) Letter = char.ToUpperInvariant(raw).ToString();

            var words = DisplayName.Replace("\"", "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => char.IsLetter(w[0])).ToList();
            Initials = words.Count switch
            {
                0 => "#",
                1 => words[0][..1].ToUpper(),
                _ => (words[0][..1] + words[^1][..1]).ToUpper(),
            };
            var org = string.Join(" · ", new[] { c.JobTitle, c.Org }.Where(s => !string.IsNullOrWhiteSpace(s) && s!.Trim() != DisplayName).Select(s => s!.Trim()));
            OrgLine = org;
            Subtitle = c.Phones.FirstOrDefault()?.Value ?? c.Emails.FirstOrDefault()?.Value ?? org;
            Values = c.Phones.Select(p => new ContactValue(ContactNames.Label(p.Label, false), p.Value, false))
                .Concat(c.Emails.Select(m => new ContactValue(ContactNames.Label(m.Label, true), m.Value, true))).ToList();
            _search = Fold(string.Join(" ", new[] { DisplayName, c.Org, c.Nickname ?? "" }.Concat(c.Emails.Select(e => e.Value))));
            _digits = string.Concat(c.Phones.Select(p => new string(p.Value.Where(char.IsDigit).ToArray()) + " "));
        }

        public bool Matches(string query, string digits) =>
            _search.Contains(query) || (digits.Length >= 3 && _digits.Contains(digits));

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class ContactValue(string label, string value, bool isEmail)
    {
        public string Label { get; } = label;
        public string Value { get; } = value;
        public bool IsEmail { get; } = isEmail;
        public string Glyph => IsEmail ? "" : "";
        public string ActionGlyph => IsEmail ? "" : "";
        public string ActionTip => IsEmail ? "Napisz e-mail" : "Zadzwoń z iPhone'a";
        public Visibility PhoneOnlyVisibility => IsEmail ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>Rodzaj etykiety – kolor plakietki.</summary>
        public string Kind => Label.ToLowerInvariant() switch
        {
            var l when l.Contains("whatsapp") => "whatsapp",
            var l when l.Contains("messenger") || l.Contains("telegram") || l.Contains("signal") || l.Contains("viber") => "messenger",
            "dom" or "faks domowy" => "home",
            "praca" or "faks w pracy" => "work",
            "inny" or "inny faks" or "telefon" or "e-mail" => "other",
            _ => "default",
        };

        public string BadgeGlyph => Kind switch
        {
            "whatsapp" or "messenger" => "\uE8BD",
            "home" => "\uE80F",
            "work" => "\uE821",
            _ when Label is "komórka" or "iPhone" => "\uE8EA",
            _ when IsEmail => "\uE715",
            _ => "\uE717",
        };
    }
}

/// <summary>Nazwy i etykiety kontaktów w czytelnej, polskiej postaci.</summary>
public static class ContactNames
{
    /// <summary>Imię i nazwisko bez powtórzeń (niektóre importy vCard dublują pseudonim z nazwiskiem).</summary>
    public static string Display(PhoneContact c)
    {
        string name = c.Name?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(c.Given) || !string.IsNullOrWhiteSpace(c.Family))
        {
            var parts = new[] { c.Given, c.Middle, c.Family }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim());
            var built = string.Join(" ", parts);
            if (built.Length > 0) name = built;
        }
        name = RemoveRepeatedTail(Regex.Replace(name, @"\s+", " ").Trim());
        if (name.Length > 0) return name;
        if (!string.IsNullOrWhiteSpace(c.Org)) return c.Org.Trim();
        if (!string.IsNullOrWhiteSpace(c.Nickname)) return c.Nickname.Trim();
        return c.Phones.FirstOrDefault()?.Value ?? c.Emails.FirstOrDefault()?.Value ?? "Bez nazwy";
    }

    /// <summary>"Jan "Serek" Kowalski "Serek" Kowalski" → "Jan "Serek" Kowalski" (koniec powtórzony dwa razy pod rząd).</summary>
    internal static string RemoveRepeatedTail(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int k = words.Count / 2; k >= 1; k--)
            {
                var tail = words.Skip(words.Count - k);
                var before = words.Skip(words.Count - 2 * k).Take(k);
                if (tail.SequenceEqual(before, StringComparer.OrdinalIgnoreCase))
                {
                    words.RemoveRange(words.Count - k, k);
                    changed = true;
                    break;
                }
            }
        }
        return string.Join(" ", words);
    }

    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mobile"] = "komórka", ["cell"] = "komórka", ["iphone"] = "iPhone", ["home"] = "dom", ["work"] = "praca",
        ["main"] = "główny", ["home fax"] = "faks domowy", ["homefax"] = "faks domowy", ["work fax"] = "faks w pracy",
        ["workfax"] = "faks w pracy", ["other fax"] = "inny faks", ["otherfax"] = "inny faks", ["pager"] = "pager",
        ["other"] = "inny", ["school"] = "szkoła", ["apple watch"] = "Apple Watch", ["applewatch"] = "Apple Watch",
        ["icloud"] = "iCloud", ["personal"] = "prywatny", ["voice"] = "telefon", ["fax"] = "faks", ["msg"] = "wiadomości",
        ["pref"] = "główny", ["internet"] = "e-mail", ["car"] = "samochód", ["isdn"] = "ISDN", ["video"] = "wideo",
    };

    /// <summary>
    /// Etykieta numeru/e-maila po polsku. Obsługuje surowe etykiety z importu vCard (Android, Outlook):
    /// "X-WhatsApp" → "WhatsApp", "X-CUSTOM(CHARSET=UTF-8,ENCODING=QUOTED-PRINTABLE,=50=72=61=63=61)" → "Praca",
    /// "_$!&lt;Mobile&gt;!$_" → "komórka".
    /// </summary>
    public static string Label(string? raw, bool email)
    {
        var fallback = email ? "e-mail" : "telefon";
        var label = (raw ?? "").Trim();
        if (label.Length == 0) return fallback;

        var apple = Regex.Match(label, @"^_\$!<(.+)>!\$_$");
        if (apple.Success) label = apple.Groups[1].Value;

        if (label.StartsWith("X-CUSTOM", StringComparison.OrdinalIgnoreCase))
            label = DecodeCustom(label) ?? "";
        else if (label.StartsWith("X-", StringComparison.OrdinalIgnoreCase))
            label = label[2..];

        label = label.Trim().Trim('(', ')', ';', ',').Trim();
        if (label.Length == 0 || Regex.IsMatch(label, @"^(CHARSET|ENCODING|TYPE)\b", RegexOptions.IgnoreCase)) return fallback;
        if (Labels.TryGetValue(label, out var pl)) return pl;
        return label.Length > 40 ? label[..40] + "…" : label;
    }

    /// <summary>X-CUSTOM(…,wartość) – ostatni element; zakodowany quoted-printable (=50=72…) dekodujemy jako UTF-8.</summary>
    private static string? DecodeCustom(string label)
    {
        int open = label.IndexOf('(');
        var inner = open >= 0 ? label[(open + 1)..].TrimEnd(')') : label["X-CUSTOM".Length..];
        var parts = inner.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToList();
        var value = parts.LastOrDefault(p => !Regex.IsMatch(p, @"^(CHARSET|ENCODING|TYPE)=", RegexOptions.IgnoreCase));
        if (value is null) return null;
        if (Regex.IsMatch(value, @"^(=[0-9A-Fa-f]{2})+$"))
        {
            try
            {
                var bytes = Regex.Matches(value, "=([0-9A-Fa-f]{2})").Select(m => Convert.ToByte(m.Groups[1].Value, 16)).ToArray();
                return Encoding.UTF8.GetString(bytes);
            }
            catch (FormatException) { return null; }
        }
        return value;
    }
}
