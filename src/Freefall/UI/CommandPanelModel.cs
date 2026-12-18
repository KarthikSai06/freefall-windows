using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Freefall.Contracts;
using FreefallCore;

namespace Freefall.UI;

public enum ConversationSender
{
    User,
    Agent,
    Error
}

public sealed record ConversationEntry(Guid Id, ConversationSender Sender, string Text);

public sealed class CommandPanelModel : INotifyPropertyChanged
{
    private const int MessageLimit = 200;

    private string _inputText = "";
    private AgentPhase _phase = AgentPhase.IdleInstance;
    private string? _activity;
    private string? _liveTranscript;
    private bool _isListening;
    private string? _pendingConfirmation;
    private bool _panelIsKey;
    private string _modelId = AppSettings.CodexProviderId;
    private TurnMetrics? _metrics;
    private string? _setupHint;

    public ObservableCollection<ConversationEntry> Messages { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public string InputText
    {
        get => _inputText;
        set { if (_inputText != value) { _inputText = value; Notify(); } }
    }

    public AgentPhase Phase
    {
        get => _phase;
        set { if (!Equals(_phase, value)) { _phase = value; Notify(); Notify(nameof(HasDetails)); } }
    }

    public string? Activity
    {
        get => _activity;
        set { if (_activity != value) { _activity = value; Notify(); Notify(nameof(HasDetails)); } }
    }

    public string? LiveTranscript
    {
        get => _liveTranscript;
        set { if (_liveTranscript != value) { _liveTranscript = value; Notify(); Notify(nameof(HasDetails)); } }
    }

    public bool IsListening
    {
        get => _isListening;
        set { if (_isListening != value) { _isListening = value; Notify(); } }
    }

    public string? PendingConfirmation
    {
        get => _pendingConfirmation;
        set { if (_pendingConfirmation != value) { _pendingConfirmation = value; Notify(); Notify(nameof(HasDetails)); } }
    }

    public bool PanelIsKey
    {
        get => _panelIsKey;
        set { if (_panelIsKey != value) { _panelIsKey = value; Notify(); } }
    }

    public string ModelId
    {
        get => _modelId;
        set { if (_modelId != value) { _modelId = value; Notify(); Notify(nameof(ShortModelName)); } }
    }

    public string ShortModelName => ModelChoice.ShortName(ModelId);

    public TurnMetrics? Metrics
    {
        get => _metrics;
        set { if (!Equals(_metrics, value)) { _metrics = value; Notify(); Notify(nameof(LatencyText)); Notify(nameof(HasDetails)); } }
    }

    public string? SetupHint
    {
        get => _setupHint;
        set { if (_setupHint != value) { _setupHint = value; Notify(); Notify(nameof(HasDetails)); } }
    }

    public bool HasDetails =>
        Phase.IsBusy ||
        !string.IsNullOrWhiteSpace(SetupHint) ||
        !string.IsNullOrWhiteSpace(LiveTranscript) ||
        Messages.Count > 0 ||
        PendingConfirmation is not null ||
        !string.IsNullOrWhiteSpace(Activity) ||
        LatencyText is not null;

    public string? LatencyText
    {
        get
        {
            if (Metrics is null) return null;
            if (Metrics.FirstActionMs is { } fa) return $"first action {fa / 1000.0:F1} s";
            if (Metrics.FirstTokenMs is { } ft) return $"first token {ft / 1000.0:F1} s";
            if (Metrics.TurnMs is { } tm) return $"turn {tm / 1000.0:F1} s";
            return null;
        }
    }

    public void AppendMessage(ConversationSender sender, string text)
    {
        Messages.Add(new ConversationEntry(Guid.NewGuid(), sender, text));
        while (Messages.Count > MessageLimit)
            Messages.RemoveAt(0);
        Notify(nameof(HasDetails));
    }

    public void ClearConversation()
    {
        Messages.Clear();
        Activity = null;
        Metrics = null;
        LiveTranscript = null;
        Notify(nameof(HasDetails));
    }

    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
