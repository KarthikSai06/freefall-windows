using System;
using FreefallCore;

namespace Freefall.App;

public enum SessionBackend
{
    Codex,
    Antigravity,
    Http
}

/// <summary>
/// Routes IClaudeSessioning between signed-in CLIs and HTTPModelSession,
/// keeping inactive backends shut down.
/// </summary>
public sealed class ModelSessionRouter : IClaudeSessioning
{
    private readonly Func<SessionBackend> _selectBackend;
    private readonly Func<IClaudeSessioning> _makeCodex;
    private readonly Func<IClaudeSessioning> _makeAntigravity;
    private readonly Func<HTTPModelSession> _makeHttp;

    private IClaudeSessioning? _codex;
    private IClaudeSessioning? _antigravity;
    private HTTPModelSession? _http;
    private IClaudeSessioning? _active;

    private Action<ClaudeEvent>? _eventHandler;
    private Action<string?>? _terminationHandler;

    public bool IsLaunchingApi { get; private set; }

    public ModelSessionRouter(
        Func<SessionBackend> selectBackend,
        Func<IClaudeSessioning> makeCodex,
        Func<IClaudeSessioning> makeAntigravity,
        Func<HTTPModelSession> makeHttp)
    {
        _selectBackend = selectBackend;
        _makeCodex = makeCodex;
        _makeAntigravity = makeAntigravity;
        _makeHttp = makeHttp;
    }

    public Action<ClaudeEvent>? EventHandler
    {
        get => _eventHandler;
        set
        {
            _eventHandler = value;
            if (_active is not null) _active.EventHandler = value;
        }
    }

    public Action<string?>? TerminationHandler
    {
        get => _terminationHandler;
        set
        {
            _terminationHandler = value;
            if (_active is not null) _active.TerminationHandler = value;
        }
    }

    public bool IsRunning => _active?.IsRunning ?? false;

    public void Start() => Launch(() => Select().Start());

    public void Send(string text, byte[]? imageJpeg, MessagePriority? priority = null)
    {
        if (_active is null) Start();
        _active!.Send(text, imageJpeg, priority);
    }

    public void Interrupt() => _active?.Interrupt();

    public void Restart(ClaudeLaunchConfig? config = null) =>
        Launch(() => Select().Restart(config));

    public void Shutdown()
    {
        if (_active is not null)
        {
            _active.EventHandler = null;
            _active.TerminationHandler = null;
        }
        _codex?.Shutdown();
        _antigravity?.Shutdown();
        _http?.Shutdown();
        _active = null;
    }

    public void WarmUp()
    {
        if (_selectBackend() != SessionBackend.Http || _http is null || !ReferenceEquals(_active, _http) || !_http.IsRunning)
            return;
        _http.WarmUp();
    }

    private IClaudeSessioning Select()
    {
        var target = _selectBackend() switch
        {
            SessionBackend.Http => _http ??= _makeHttp(),
            SessionBackend.Antigravity => _antigravity ??= _makeAntigravity(),
            SessionBackend.Codex => _codex ??= _makeCodex(),
            _ => throw new InvalidOperationException("Unknown provider.")
        };

        if (!ReferenceEquals(_active, target))
        {
            if (_active is not null)
            {
                _active.EventHandler = null;
                _active.TerminationHandler = null;
                _active.Shutdown();
            }
            target.EventHandler = _eventHandler;
            target.TerminationHandler = _terminationHandler;
            _active = target;
        }
        return target;
    }

    private void Launch(Action body)
    {
        IsLaunchingApi = _selectBackend() == SessionBackend.Http;
        try { body(); }
        finally { IsLaunchingApi = false; }
    }
}
