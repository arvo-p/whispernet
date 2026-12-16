using System.Collections;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Whispernet.Client.Wpf.Conversations;

namespace Whispernet.Client.Wpf.Views;

/// <summary>
/// Colonne 3 : affiche n'importe quelle <see cref="IConversation"/> (salon de groupe ou DM).
/// Gère l'envoi, l'indicateur de saisie et le blocage du champ pendant un calcul Hashcash.
/// </summary>
public partial class ChatColumn : UserControl
{
    private static readonly TimeSpan TypingResend = TimeSpan.FromSeconds(3);

    private readonly ObservableCollection<ChatMessageItem> _messages = new();
    private readonly DispatcherTimer _typingIdleTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private IConversation? _conversation;
    private int _loadVersion;
    private bool _isSending;
    private CancellationTokenSource? _sendCts;
    private bool _isHashcashBlocked;
    private int? _hashcashBits;
    private bool _typingSent;
    private DateTime _lastTypingSentAt;

    /// <summary>Levé quand l'envoi échoue, pour afficher l'erreur dans le bandeau de la fenêtre.</summary>
    public event Action<string, bool>? FeedbackRequested;

    public ChatColumn()
    {
        InitializeComponent();
        MessagesList.ItemsSource = _messages;
        _typingIdleTimer.Tick += (_, _) => StopTyping();
    }

    public IConversation? Conversation => _conversation;

    /// <summary>Source du journal d'activité affiché en bas de la colonne.</summary>
    public void SetActivitySource(IEnumerable source) => ActivityLogListBox.ItemsSource = source;

    /// <summary>
    /// Ouvre une conversation (ou rien si null). La colonne devient propriétaire de l'objet et le libère
    /// quand une autre conversation est ouverte.
    /// </summary>
    public async void SetConversation(IConversation? conversation)
    {
        StopTyping();
        CancelPendingSend();
        if (_conversation is not null)
        {
            _conversation.MessageAdded -= OnMessageAdded;
            _conversation.MessageStatusChanged -= OnMessageStatusChanged;
            _conversation.TypingTextChanged -= OnTypingTextChanged;
            _conversation.Dispose();
        }

        _conversation = conversation;
        _messages.Clear();
        TypingText.Text = string.Empty;
        ComposerBox.Text = string.Empty;
        int version = ++_loadVersion;

        if (conversation is null)
        {
            TitleText.Text = "Aucune conversation";
            SubtitleText.Text = "Sélectionnez un groupe puis un salon, ou un pair de confiance.";
            UpdateEmptyState();
            UpdateComposerState();
            return;
        }

        TitleText.Text = conversation.Title;
        SubtitleText.Text = conversation.Subtitle;
        conversation.MessageAdded += OnMessageAdded;
        conversation.MessageStatusChanged += OnMessageStatusChanged;
        conversation.TypingTextChanged += OnTypingTextChanged;
        UpdateComposerState();
        EmptyText.Text = "Chargement…";

        try
        {
            IReadOnlyList<ChatMessageItem> history = await conversation.LoadMessagesAsync();
            if (version != _loadVersion) return; // une autre conversation a été ouverte entre-temps
            foreach (ChatMessageItem item in history) AddIfNew(item);
        }
        catch (Exception ex)
        {
            if (version != _loadVersion) return;
            FeedbackRequested?.Invoke($"Impossible de charger l'historique : {ex.Message}", true);
        }

        UpdateEmptyState();
        ScrollToEnd();
        if (conversation.CanSend) ComposerBox.Focus();
    }

    /// <summary>Hashcash (manuel, section 6) : bloque la saisie pendant le calcul de la preuve de travail.</summary>
    public void SetComposerBlocked(bool blocked, int? difficultyBits)
    {
        _isHashcashBlocked = blocked;
        _hashcashBits = difficultyBits;
        UpdateComposerState();
    }

    private void UpdateComposerState()
    {
        bool canSend = _conversation?.CanSend == true;
        bool enabled = canSend && !_isHashcashBlocked && !_isSending;
        ComposerBox.IsEnabled = enabled;
        SendButton.IsEnabled = enabled;

        // Toujours dire pourquoi la saisie est bloquée.
        string? status = null;
        if (_conversation is null) status = "Choisissez un salon ou un pair de confiance pour écrire.";
        else if (!canSend) status = _conversation.DisabledReason ?? "Envoi indisponible pour cette conversation.";
        else if (_isHashcashBlocked)
            status = _hashcashBits is { } bits
                ? $"Calcul anti-spam Hashcash en cours ({bits} bits)…"
                : "Calcul anti-spam Hashcash en cours…";
        else if (_isSending) status = "Envoi…";

        ComposerStatusText.Text = status ?? string.Empty;
        ComposerStatusText.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateEmptyState()
    {
        bool empty = _messages.Count == 0;
        EmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = _conversation?.PlaceholderText ?? "Choisissez une conversation.";
    }

    private void OnMessageAdded(ChatMessageItem item)
    {
        AddIfNew(item);
        UpdateEmptyState();
        ScrollToEnd();
    }

    private void AddIfNew(ChatMessageItem item)
    {
        ChatMessageItem? existing = _messages.FirstOrDefault(m => m.Id == item.Id);
        if (existing is not null)
        {
            existing.StatusText = item.StatusText;
            return;
        }
        _messages.Add(item);
    }

    private void OnMessageStatusChanged(string id, string statusText)
    {
        ChatMessageItem? item = _messages.FirstOrDefault(m => m.Id == id);
        if (item is not null && item.IsOutgoing) item.StatusText = statusText;
    }

    private void OnTypingTextChanged(string? text) => TypingText.Text = text ?? string.Empty;

    private void ScrollToEnd()
    {
        if (_messages.Count > 0) MessagesList.ScrollIntoView(_messages[^1]);
    }

    private void OnComposerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            _ = SendAsync();
        }
    }

    private void OnSendClick(object sender, RoutedEventArgs e) => _ = SendAsync();

    private void CancelPendingSend()
    {
        CancellationTokenSource? previous = _sendCts;
        _sendCts = null;
        _isSending = false;
        if (previous is not null)
        {
            try { previous.Cancel(); } catch { }
            previous.Dispose();
        }
    }

    private async Task SendAsync()
    {
        IConversation? conversation = _conversation;
        string text = ComposerBox.Text.Trim();
        if (conversation is null || !conversation.CanSend || text.Length == 0 || _isSending) return;

        var sendCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _sendCts = sendCts;
        _isSending = true;
        UpdateComposerState();
        try
        {
            await conversation.SendAsync(text, sendCts.Token);
            if (ReferenceEquals(conversation, _conversation)) ComposerBox.Clear();
            StopTyping();
        }
        catch (OperationCanceledException) when (sendCts.IsCancellationRequested && ReferenceEquals(_sendCts, sendCts))
        {
            FeedbackRequested?.Invoke("Envoi expiré (délai réseau dépassé) : le message local reste disponible.", true);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"Message non envoyé : {ex.Message}", true);
        }
        finally
        {
            if (ReferenceEquals(_sendCts, sendCts))
            {
                _sendCts = null;
                _isSending = false;
                UpdateComposerState();
                if (ComposerBox.IsEnabled) ComposerBox.Focus();
            }
            sendCts.Dispose();
        }
    }

    // Indicateur de saisie : « en train d'écrire » au plus toutes les 3 s, « arrêté » après 4 s sans frappe.
    private void OnComposerTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_conversation is null || !_conversation.CanSend) return;

        if (ComposerBox.Text.Length == 0)
        {
            StopTyping();
            return;
        }

        _typingIdleTimer.Stop();
        _typingIdleTimer.Start();
        if (!_typingSent || DateTime.UtcNow - _lastTypingSentAt > TypingResend)
        {
            _typingSent = true;
            _lastTypingSentAt = DateTime.UtcNow;
            _ = SafeTypingAsync(_conversation, true);
        }
    }

    private void StopTyping()
    {
        _typingIdleTimer.Stop();
        if (!_typingSent || _conversation is null) return;
        _typingSent = false;
        _ = SafeTypingAsync(_conversation, false);
    }

    private static async Task SafeTypingAsync(IConversation conversation, bool isTyping)
    {
        try { await conversation.NotifyTypingAsync(isTyping); }
        catch { /* L'indicateur de saisie est best-effort. */ }
    }
}
