using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Tandem.Bluetooth;

namespace Tandem;

/// <summary>SMS-y z iPhone'a (Bluetooth): rozmowy po lewej, dymki i odpisywanie po prawej. Dane trzyma App (Messages, MessageStore).</summary>
public partial class MessagesPage : UserControl
{
    /// <summary>Otwarta rozmowa: klucz numeru; null = nic albo pisanie do nowego numeru.</summary>
    private string? _key;
    private string _address = "";
    private string? _name;
    private string _suggested = "";
    private bool _composing;
    private bool _updating;
    /// <summary>Co jest teraz w dymkach – bez zmian nie przerysowujemy (nie skacze przewijanie ani zaznaczony tekst).</summary>
    private string _shown = "";
    /// <summary>Niewysłane teksty – przełączenie rozmowy ich nie gubi ani nie przenosi do innej osoby.</summary>
    private readonly Dictionary<string, string> _drafts = [];

    public MessagesPage()
    {
        InitializeComponent();
        Reload();
    }

    private static App? Tandem => Application.Current as App;
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    public void Activate()
    {
        Reload();
        if (Tandem is not { Config.PhoneMessages: true } app) return;
        _ = app.RefreshMessagesAsync();
        _ = app.RefreshContactBookAsync();
    }

    /// <summary>iPhone się połączył – dociągamy kontakty do podpowiedzi.</summary>
    public void OnConnectionChanged()
    {
        if (IsVisible && Tandem is { Config.PhoneMessages: true } app) _ = app.RefreshContactBookAsync();
    }

    /// <summary>Odświeża widok z historii (nowe wiadomości, zmiana stanu połączenia).</summary>
    public void Reload()
    {
        if (Tandem is not { Config: not null } app) return;
        bool enabled = app.Config.PhoneMessages;
        Chat.Visibility = HeaderButtons.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = enabled ? app.MessagesStatus : "";
        RefreshButton.IsEnabled = !app.MessagesRefreshing;
        if (!enabled) return;

        if (_key is not null && IsVisible) app.MessageStore.MarkRead(_key);

        ShowConversations(app);
        if (_key is not null) ShowName();
        if (_composing) ShowSuggestions();
        ShowThread();
    }

    /// <summary>Lista po lewej: rozmowy, a podczas szukania także osoby z kontaktów, do których jeszcze nie pisano.</summary>
    private void ShowConversations(App app)
    {
        var query = SearchBox.Text.Trim();
        var rows = new List<PersonRow>();
        var known = new HashSet<string>();
        foreach (var group in app.MessageStore.Messages.GroupBy(m => MessageStore.Key(m.Address)))
        {
            var row = new ConversationRow(group.Key, group.OrderBy(m => m.At).ToList(), app.ContactBook.NameOf(group.First().Address));
            if (query.Length > 0 && !row.Search(query)) continue;
            rows.Add(row);
            known.Add(row.Key);
        }
        rows = rows.OrderByDescending(r => ((ConversationRow)r).LastAt).ToList();
        if (query.Length > 0) rows.AddRange(app.ContactBook.Find(query).Where(e => known.Add(MessageStore.Key(e.Number))).Select(e => new ContactRow(e)));

        var view = new ListCollectionView(rows);
        if (query.Length > 0) view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PersonRow.Section)));
        _updating = true;
        ConversationsList.ItemsSource = view;
        ConversationsList.SelectedItem = rows.FirstOrDefault(r => r.Key == _key);
        _updating = false;
        SearchEmpty.Visibility = query.Length > 0 && rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchEmpty.Text = app.ContactBook.Count > 0 ? "Nic nie znaleziono." : "Nic nie znaleziono w rozmowach. " + NoContacts;
    }

    private const string NoContacts = "Otwórz Tandem na iPhonie, żeby wczytać kontakty.";

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Tandem is { Config: not null } app) ShowConversations(app);
    }

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) SearchBox.Text = "";
        else if (e.Key == Key.Enter && SearchBox.Text.Trim().Length > 0 && ConversationsList.Items.Cast<PersonRow>().FirstOrDefault() is { } row)
            Open(row.Address, row.Name);
        else return;
        e.Handled = true;
    }

    private void ShowName()
    {
        var name = Tandem!.MessageStore.Messages.LastOrDefault(m => MessageStore.Key(m.Address) == _key && m.Name.Length > 0)?.Name
            ?? Tandem.ContactBook.NameOf(_address) ?? _name;
        ThreadName.Text = string.IsNullOrWhiteSpace(name) ? _address : name;
        ThreadAddress.Text = _address;
        ThreadAddress.Visibility = ThreadName.Text == _address ? Visibility.Collapsed : Visibility.Visible;
        var letters = ThreadName.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetter(w[0])).Take(2)
            .Select(w => char.ToUpper(w[0], Polish));
        var initials = string.Concat(letters);
        ThreadInitials.Text = initials.Length > 0 ? initials : "#";
        CallButton.Visibility = MessageStore.CanReply(_address) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Call_Click(object sender, RoutedEventArgs e) =>
        _ = PhoneActions.AskAsync("phone.call", _address, ThreadName.Text == _address ? null : ThreadName.Text, Window.GetWindow(this) as SettingsWindow);

    private void ShowThread()
    {
        bool open = _key is not null || _composing;
        Thread.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        NoSelection.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        if (!open) return;

        ThreadHeader.Visibility = _composing ? Visibility.Collapsed : Visibility.Visible;
        NewHeader.Visibility = Suggestions.Visibility = _composing ? Visibility.Visible : Visibility.Collapsed;
        var messages = _key is null ? [] : Tandem!.MessageStore.Messages.Where(m => MessageStore.Key(m.Address) == _key).OrderBy(m => m.At).ToList();
        bool canReply = _composing || MessageStore.CanReply(_address);
        ReplyRow.Visibility = canReply ? Visibility.Visible : Visibility.Collapsed;
        CannotReply.Visibility = canReply ? Visibility.Collapsed : Visibility.Visible;

        var content = $"{_key}|{DateTime.Today:d}|" + string.Join("|", messages.Select(m => $"{m.At.Ticks}{m.Status}{m.Text.Length}"));
        if (content == _shown) return;
        _shown = content;

        var rows = new List<BubbleRow>();
        DateTime? day = null;
        foreach (var m in messages)
        {
            var date = m.At.LocalDateTime.Date;
            rows.Add(new BubbleRow(m, date != day));
            day = date;
        }
        ThreadList.ItemsSource = rows;
        Dispatcher.BeginInvoke(ThreadScroll.ScrollToEnd, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // ---------------------------------------------------------------- wybór rozmowy

    private void Conversations_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || ConversationsList.SelectedItem is not PersonRow row) return;
        Open(row.Address, row.Name);
    }

    /// <summary>Otwiera rozmowę z numerem (także nową – z Kontaktów).</summary>
    public void Open(string address, string? name)
    {
        KeepDraft();
        _composing = false;
        _key = MessageStore.Key(address);
        _address = address;
        _name = name;
        ReplyBox.Text = _drafts.GetValueOrDefault(_key, "");
        Tandem!.MessageStore.MarkRead(_key);
        Reload();
        Tandem.UpdateMessagesBadge();
        if (ReplyRow.IsVisible) ReplyBox.Focus();
    }

    /// <summary>Otwiera najnowszą rozmowę z osobą o tej nazwie (kliknięte powiadomienie).</summary>
    public void OpenByName(string name)
    {
        var last = Tandem!.MessageStore.Messages.LastOrDefault(m => !m.Outgoing && (m.Name == name || m.Address == name));
        if (last is not null) Open(last.Address, last.Name);
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        KeepDraft();
        (_key, _address, _composing) = (null, "", true);
        NumberBox.Text = "";
        ReplyBox.Text = "";
        Reload();
        NumberBox.Focus();
    }

    // ---------------------------------------------------------------- „Do:” z podpowiedziami

    private void ShowSuggestions()
    {
        var query = NumberBox.Text.Trim();
        var book = Tandem!.ContactBook;
        // Odświeżenie SMS-ów w trakcie wybierania nie może ruszyć zaznaczenia ani przewinięcia.
        var content = $"{book.Version}|{query}";
        if (content == _suggested) return;
        _suggested = content;
        var rows = book.Find(query).Select(e => new ContactRow(e)).ToList();
        SuggestionsList.ItemsSource = rows;
        bool number = MessageStore.CanReply(query);
        // Przy wpisanej nazwie Enter bierze pierwszą osobę; przy numerze – dokładnie ten numer.
        if (query.Length > 0 && !number && rows.Count > 0) SuggestionsList.SelectedIndex = 0;
        SuggestionsHint.Text = rows.Count > 0 ? "" : number ? "Naciśnij Enter, żeby napisać na ten numer."
            : book.Count == 0 ? NoContacts + " Numer możesz wpisać ręcznie." : "Nie ma takiej osoby w kontaktach.";
        SuggestionsHint.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Number_Changed(object sender, TextChangedEventArgs e)
    {
        NumberHint.Visibility = NumberBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_composing) ShowSuggestions();
    }

    private void Number_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Up)
        {
            int last = SuggestionsList.Items.Count - 1;
            if (last < 0) return;
            SuggestionsList.SelectedIndex = Math.Clamp(SuggestionsList.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, last);
            SuggestionsList.ScrollIntoView(SuggestionsList.SelectedItem);
        }
        else if (e.Key == Key.Enter)
        {
            if (SuggestionsList.SelectedItem is ContactRow row) Pick(row.Address, row.Name);
            else if (MessageStore.CanReply(NumberBox.Text.Trim())) Pick(NumberBox.Text.Trim(), null);
        }
        else return;
        e.Handled = true;
    }

    private void Suggestions_Click(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(SuggestionsList, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: ContactRow row })
            Pick(row.Address, row.Name);
    }

    /// <summary>Wybrana osoba: otwiera rozmowę, zabierając tekst wpisany przed wyborem.</summary>
    private void Pick(string address, string? name)
    {
        var text = ReplyBox.Text;
        Open(address, name);
        if (text.Length == 0 || ReplyBox.Text.Length > 0) return;
        ReplyBox.Text = text;
        ReplyBox.CaretIndex = text.Length;
    }

    private void KeepDraft()
    {
        if (_key is not null) _drafts[_key] = ReplyBox.Text;
    }

    // ---------------------------------------------------------------- wysyłanie

    private void Send_Click(object sender, RoutedEventArgs e) => Send();

    private void Reply_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return; // Shift+Enter = nowa linia
        e.Handled = true;
        if (!e.IsRepeat) Send();
    }

    private void Reply_Changed(object sender, TextChangedEventArgs e) =>
        ReplyHint.Visibility = ReplyBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void Send()
    {
        var text = ReplyBox.Text.Trim();
        if (text.Length == 0) return;
        if (_composing)
        {
            var number = NumberBox.Text.Trim();
            if (!MessageStore.CanReply(number))
            {
                (Window.GetWindow(this) as SettingsWindow)?.ShowToast("Wybierz osobę z listy albo wpisz numer");
                NumberBox.Focus();
                return;
            }
            ReplyBox.Text = "";
            Open(number, null);
        }
        ReplyBox.Text = "";
        _drafts.Remove(_key!);
        _ = Tandem!.SendMessageAsync(_address, ThreadName.Text == _address ? "" : ThreadName.Text, text);
    }

    // ---------------------------------------------------------------- nagłówek

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = Tandem!.RefreshMessagesAsync();

    private void Enable_Click(object sender, RoutedEventArgs e)
    {
        Tandem!.Config.PhoneMessages = true;
        Tandem.Config.Save();
        Activate();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            "Usunąć historię wiadomości z tego komputera?\n\nNa iPhonie nic się nie zmieni, a najnowsze wiadomości pobiorą się ponownie przy odświeżeniu. Wysłanych z Tandem nie da się tu odzyskać.",
            "Wyczyść historię", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        Tandem!.MessageStore.Clear();
        _drafts.Clear();
        (_key, _address, _composing) = (null, "", false);
        Reload();
        Tandem.UpdateMessagesBadge();
    }

    // ---------------------------------------------------------------- wiersze

    /// <summary>Wspólny wygląd wiersza: rozmowa albo osoba z kontaktów.</summary>
    public abstract class PersonRow
    {
        public abstract string Section { get; }
        public abstract string Key { get; }
        public abstract string Address { get; }
        public abstract string Name { get; }
        public abstract string Preview { get; }
        public virtual string Time => "";
        public virtual bool Unread => false;

        public string Initials
        {
            get
            {
                var letters = Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetter(w[0])).Take(2).Select(w => char.ToUpper(w[0], Polish));
                var text = string.Concat(letters);
                return text.Length > 0 ? text : "#";
            }
        }
    }

    public sealed class ContactRow(BookEntry entry) : PersonRow
    {
        public override string Section => "Kontakty";
        public override string Key => MessageStore.Key(entry.Number);
        public override string Address => entry.Number;
        public override string Name => entry.Name;
        public override string Preview => $"{entry.Label} · {entry.Number}";
    }

    public sealed class ConversationRow(string key, List<StoredMessage> messages, string? contactName) : PersonRow
    {
        private readonly StoredMessage _last = messages[^1];
        /// <summary>Wiadomość pokazana w wierszu: ostatnia, a przy szukaniu po treści – ta znaleziona.</summary>
        private StoredMessage _shownMessage = messages[^1];
        public override string Section => "Rozmowy";
        public override string Key { get; } = key;
        public DateTimeOffset LastAt => _last.At;
        public override string Address => _last.Address;
        public override string Name => messages.LastOrDefault(m => m.Name.Length > 0)?.Name ?? contactName ?? Address;
        public override string Preview => (_shownMessage.Outgoing ? "Ty: " : "") + _shownMessage.Text.ReplaceLineEndings(" ");
        public override bool Unread => messages.Any(m => m.Unread);

        /// <summary>Pasuje po nazwie, numerze albo treści którejś wiadomości.</summary>
        public bool Search(string query)
        {
            if (ContactBook.Matches(query, ContactsPage.Fold(Name), ContactBook.Digits(Address))) return true;
            var text = ContactsPage.Fold(query);
            if (messages.LastOrDefault(m => ContactsPage.Fold(m.Text).Contains(text)) is not { } found) return false;
            _shownMessage = found;
            return true;
        }

        public override string Time
        {
            get
            {
                var at = _shownMessage.At.LocalDateTime;
                return at.Date == DateTime.Today ? at.ToString("HH:mm") : at.Date == DateTime.Today.AddDays(-1) ? "wczoraj" : at.ToString("d MMM", Polish);
            }
        }
    }

    public sealed class BubbleRow(StoredMessage message, bool firstOfDay)
    {
        public string Text => message.Text.Length > 0 ? message.Text : "Załącznik – otwórz na iPhonie";
        public bool Outgoing => message.Outgoing;
        public bool Problem => message.Status is MessageStatus.Failed or MessageStatus.Unknown;
        public Visibility DayVisibility => firstOfDay ? Visibility.Visible : Visibility.Collapsed;

        public string Day
        {
            get
            {
                var date = message.At.LocalDateTime.Date;
                return date == DateTime.Today ? "Dzisiaj" : date == DateTime.Today.AddDays(-1) ? "Wczoraj" : date.ToString("dddd, d MMMM", Polish);
            }
        }

        public string Info => message.Status switch
        {
            MessageStatus.Sending => "Wysyłanie…",
            MessageStatus.Failed => "Nie wysłano",
            MessageStatus.Unknown => "Nie wiadomo, czy wyszła – sprawdź na iPhonie",
            _ => message.At.LocalDateTime.ToString("HH:mm"),
        };
    }
}
