using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Tandem.Bluetooth;

namespace Tandem;

/// <summary>SMS-y z iPhone'a (Bluetooth): rozmowy po lewej, dymki i odpisywanie po prawej. Dane trzyma App (Messages, MessageStore).</summary>
public partial class MessagesPage : UserControl
{
    /// <summary>Otwarta rozmowa: klucz numeru; null = nic albo pisanie do nowego numeru.</summary>
    private string? _key;
    private string _address = "";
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
        if (Tandem is { Config.PhoneMessages: true } app) _ = app.RefreshMessagesAsync();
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

        _updating = true;
        var rows = app.MessageStore.Messages
            .GroupBy(m => MessageStore.Key(m.Address))
            .Select(g => new ConversationRow(g.Key, g.OrderBy(m => m.At).ToList()))
            .OrderByDescending(r => r.LastAt).ToList();
        ConversationsList.ItemsSource = rows;
        ConversationsList.SelectedItem = rows.FirstOrDefault(r => r.Key == _key);
        _updating = false;
        ShowThread();
    }

    private void ShowThread()
    {
        bool open = _key is not null || _composing;
        Thread.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        NoSelection.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        if (!open) return;

        ThreadHeader.Visibility = _composing ? Visibility.Collapsed : Visibility.Visible;
        NewHeader.Visibility = _composing ? Visibility.Visible : Visibility.Collapsed;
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
        if (_updating || ConversationsList.SelectedItem is not ConversationRow row) return;
        Open(row.Address, row.Name);
    }

    /// <summary>Otwiera rozmowę z numerem (także nową – z Kontaktów).</summary>
    public void Open(string address, string? name)
    {
        KeepDraft();
        _composing = false;
        _key = MessageStore.Key(address);
        _address = address;
        var known = Tandem!.MessageStore.Messages.LastOrDefault(m => MessageStore.Key(m.Address) == _key && m.Name.Length > 0)?.Name;
        ThreadName.Text = known ?? (string.IsNullOrWhiteSpace(name) ? address : name);
        ThreadAddress.Text = address;
        ThreadAddress.Visibility = ThreadName.Text == address ? Visibility.Collapsed : Visibility.Visible;
        ReplyBox.Text = _drafts.GetValueOrDefault(_key, "");
        Tandem.MessageStore.MarkRead(_key);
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
                (Window.GetWindow(this) as SettingsWindow)?.ShowToast("Wpisz numer telefonu");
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

    public sealed class ConversationRow(string key, List<StoredMessage> messages)
    {
        private readonly StoredMessage _last = messages[^1];
        public string Key { get; } = key;
        public DateTimeOffset LastAt => _last.At;
        public string Address => _last.Address;
        public string Name => messages.LastOrDefault(m => m.Name.Length > 0)?.Name ?? Address;
        public string Preview => (_last.Outgoing ? "Ty: " : "") + _last.Text.ReplaceLineEndings(" ");
        public bool Unread => messages.Any(m => m.Unread);

        public string Time
        {
            get
            {
                var at = _last.At.LocalDateTime;
                return at.Date == DateTime.Today ? at.ToString("HH:mm") : at.Date == DateTime.Today.AddDays(-1) ? "wczoraj" : at.ToString("d MMM", Polish);
            }
        }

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
