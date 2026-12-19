using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FreefallCore;

/// <summary>Why <see cref="HTTPModelSession.ListModelsAsync"/> failed, as a message for the user.</summary>
public sealed class ModelListingError : Exception, IEquatable<ModelListingError>
{
    public string ErrorDescription => Message;

    public ModelListingError(string message) : base(message)
    {
    }

    public bool Equals(ModelListingError? other) =>
        other is not null && Message == other.Message;

    public override bool Equals(object? obj) => Equals(obj as ModelListingError);
    public override int GetHashCode() => Message.GetHashCode(StringComparison.Ordinal);
}

/// <summary>
/// The model backend for HTTP APIs: any Anthropic Messages-compatible endpoint, any OpenAI Chat
/// Completions-compatible endpoint, or a local Ollama server. Drop-in replacement for <c>ClaudeSession</c>.
/// </summary>
public sealed class HTTPModelSession : IClaudeSessioning, IDisposable
{
    public Action<ClaudeEvent>? EventHandler { get; set; }
    /// <summary>Never called: there is no process that could exit.</summary>
    public Action<string?>? TerminationHandler { get; set; }

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _isRunning;
        }
    }

    private readonly object _gate = new();
    private readonly Func<HTTPModelConfig?> _configProvider;
    private readonly HttpClientLease _lease;
    private readonly SynchronizationContext? _syncContext;

    private bool _isRunning;
    private List<HTTPChatMessage> _history = new();
    private readonly List<QueuedTurn> _queue = new();
    private ActiveTurn? _active;
    private ulong _nextTurnId;

    private readonly Queue<ClaudeEvent> _outbox = new();
    private bool _isFlushing;
    private bool _flushScheduled;

    private (string Key, long AtTimestamp)? _lastWarmUp;
    private readonly Dictionary<HTTPModelFeature, HashSet<string>> _rejectedFeatures = new();

    internal TimeSpan WarmUpInterval { get; set; } = TimeSpan.FromSeconds(20);
    internal int HistoryTurnLimit { get; set; } = 60;
    internal int HistoryTrimTarget { get; set; } = 50;

    internal IReadOnlyList<HTTPChatMessage> HistorySnapshot
    {
        get
        {
            lock (_gate) return _history.ToArray();
        }
    }

    internal int QueuedTurnCount
    {
        get
        {
            lock (_gate) return _queue.Count;
        }
    }

    internal bool HasActiveTurn
    {
        get
        {
            lock (_gate) return _active is not null;
        }
    }

    private readonly record struct QueuedTurn(ulong Id, List<HTTPChatMessage.Block> Blocks);

    private sealed class ActiveTurn
    {
        public ulong Id { get; }
        public HTTPModelConfig Config { get; }
        public long StartedAtTimestamp { get; } = Stopwatch.GetTimestamp();
        public CancellationTokenSource Cts { get; } = new();
        public bool MessageStarted { get; set; }
        public bool Finished { get; set; }
        public StringBuilder Text { get; } = new();
        public HTTPUsage Usage;
        public string? StopReason { get; set; }
        public HashSet<HTTPModelFeature> DisabledFeatures { get; }

        public ActiveTurn(ulong id, HTTPModelConfig config, HashSet<HTTPModelFeature> disabledFeatures)
        {
            Id = id;
            Config = config;
            DisabledFeatures = disabledFeatures;
        }

        public HTTPModelConfig EffectiveConfig
        {
            get
            {
                int limit = new HTTPModelRequestPlan(
                    Config,
                    Array.Empty<HTTPChatMessage>(),
                    DisabledFeatures).OutputTokenLimit;
                return Config with { MaxTokens = limit };
            }
        }

        public int DurationMs => (int)Stopwatch.GetElapsedTime(StartedAtTimestamp).TotalMilliseconds;
    }

    public HTTPModelSession(Func<HTTPModelConfig?> configProvider, HttpMessageHandler? messageHandler = null)
    {
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _syncContext = SynchronizationContext.Current;
        bool owned = messageHandler is null;
        HttpMessageHandler handler = messageHandler ?? MakeDefaultHandler();
        var client = new HttpClient(handler, disposeHandler: owned)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _lease = new HttpClientLease(client, owned: true);
    }

    public void Dispose()
    {
        Shutdown();
        _lease.Retire();
    }

    /// <summary>
    /// Creates the default <see cref="SocketsHttpHandler"/> tuned for streaming with
    /// <see cref="SocketsHttpHandler.AllowAutoRedirect"/> disabled so <see cref="HTTPRedirectGuard"/>
    /// enforces same-origin redirects explicitly.
    /// </summary>
    public static SocketsHttpHandler MakeDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15),
        MaxConnectionsPerServer = 4,
        AutomaticDecompression = DecompressionMethods.None
    };

    private static HttpClient CreateEphemeralClient(HttpMessageHandler? messageHandler, out bool disposeClient)
    {
        disposeClient = true;
        if (messageHandler is null)
        {
            return new HttpClient(MakeDefaultHandler(), disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }
        return new HttpClient(messageHandler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    // MARK: IClaudeSessioning

    public void Start()
    {
        lock (_gate)
        {
            if (_isRunning) return;
            var config = ValidConfig();
            _isRunning = true;
            DeliverLaterLocked(new[] { new ClaudeEvent.Initialized(Guid.NewGuid().ToString(), config.Model) });
        }
        WarmUp();
    }

    public void Send(string text, byte[]? imageJpeg, MessagePriority? priority = null)
    {
        Start();
        lock (_gate)
        {
            _nextTurnId++;
            var blocks = new List<HTTPChatMessage.Block>(2);
            if (imageJpeg is not null) blocks.Add(new HTTPChatMessage.Block.Jpeg(imageJpeg));
            blocks.Add(new HTTPChatMessage.Block.Text(text));
            _queue.Add(new QueuedTurn(_nextTurnId, blocks));

            if (priority == MessagePriority.Now && _active is not null)
            {
                InterruptLocked();
            }
            else
            {
                StartNextTurnIfIdleLocked();
            }
        }
    }

    public void Interrupt()
    {
        lock (_gate)
        {
            InterruptLocked();
        }
    }

    private void InterruptLocked()
    {
        if (_active is not { } turn) return;
        _active = null;
        turn.Finished = true;
        CancelTurn(turn);

        string partial = turn.Text.ToString();
        if (!string.IsNullOrEmpty(partial))
            _history.Add(HTTPChatMessage.Assistant(partial));

        var events = new List<ClaudeEvent>(2);
        if (turn.MessageStarted)
            events.Add(new ClaudeEvent.MessageStop());
        events.Add(new ClaudeEvent.Result(new TurnResult
        {
            IsError = false,
            Subtype = "interrupted",
            Text = string.IsNullOrEmpty(partial) ? null : partial,
            DurationMs = turn.DurationMs,
            InputTokens = turn.Usage.Input,
            OutputTokens = turn.Usage.Output,
            CacheReadTokens = turn.Usage.CacheRead,
            TerminalReason = "interrupted"
        }));

        DeliverLaterLocked(events);
        StartNextTurnIfIdleLocked();
    }

    public void Restart(ClaudeLaunchConfig? config = null)
    {
        _ = config;
        lock (_gate)
        {
            DropEverythingLocked();
            HTTPModelConfig current;
            try
            {
                current = ValidConfig();
            }
            catch
            {
                _isRunning = false;
                throw;
            }
            _isRunning = true;
            DeliverLaterLocked(new[] { new ClaudeEvent.Initialized(Guid.NewGuid().ToString(), current.Model) });
        }
        WarmUp();
    }

    public void Shutdown()
    {
        lock (_gate)
        {
            DropEverythingLocked();
            _isRunning = false;
        }
    }

    // MARK: Warm-up

    public void WarmUp()
    {
        _ = WarmUpAsync();
    }

    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        HTTPModelConfig? config = _configProvider();
        if (config is null || config.ValidationError() is not null) return;
        var warmUp = HTTPModelWire.WarmUpRequestFactory(config);
        if (warmUp is null) return;

        string key = $"{config.Backend}|{config.BaseUrl}|{config.Model}";
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_lastWarmUp is { } last &&
                last.Key == key &&
                Stopwatch.GetElapsedTime(last.AtTimestamp, now) < WarmUpInterval)
            {
                return;
            }
            _lastWarmUp = (key, now);
        }

        try
        {
            await _lease.WithClientAsync(async client =>
            {
                using var response = await HTTPModelTransport.SendWithRedirectsAsync(
                    client,
                    warmUp.Value.Factory,
                    warmUp.Value.InitialUri,
                    warmUp.Value.Method,
                    warmUp.Value.Timeout,
                    ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch
        {
            // Fire-and-forget warm-up ignores errors.
        }
    }

    // MARK: Settings helpers

    public static async Task<ModelConnectionTest> TestConnectionAsync(
        HTTPModelConfig config,
        HttpMessageHandler? messageHandler = null,
        CancellationToken ct = default)
    {
        if (config.ValidationError() is { } problem)
            return new ModelConnectionTest(false, null, null, problem.ErrorDescription);

        var probe = config with
        {
            SystemPrompt = "You are a connection test. Reply with exactly one word.",
            MaxTokens = config.Backend == ModelBackend.OpenAI ? 512 : 64,
            DisableThinking = true,
            PromptCaching = false,
            CompactOlderScreens = false
        };
        var plan = new HTTPModelRequestPlan(
            probe,
            new[] { HTTPChatMessage.User(new HTTPChatMessage.Block.Text("Reply with the word: ready")) });

        using var client = CreateEphemeralClient(messageHandler, out _);
        long started = Stopwatch.GetTimestamp();
        int? firstTokenMs = null;

        try
        {
            await HTTPModelTransport.RunAsync(plan, client, ev =>
            {
                if (ev is HTTPStreamEvent.Text && !firstTokenMs.HasValue)
                    firstTokenMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            int failMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Exception mapped = ex is HTTPModelFailure or HTTPModelSessionError
                ? ex
                : HTTPModelErrors.ClassifyException(ex, ct);
            return new ModelConnectionTest(false, firstTokenMs, failMs, HTTPModelErrors.Message(mapped, config));
        }

        int totalMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        string msg = $"Connected to {config.ProviderName} ({config.Model})";
        msg += firstTokenMs.HasValue
            ? $". First token in {firstTokenMs.Value} ms."
            : ", but the reply was empty.";
        return new ModelConnectionTest(true, firstTokenMs, totalMs, msg);
    }

    public static async Task<IReadOnlyList<string>> OllamaModelsAsync(
        Uri baseUrl,
        HttpMessageHandler? messageHandler = null,
        CancellationToken ct = default)
    {
        using var client = CreateEphemeralClient(messageHandler, out _);
        Uri url = HTTPModelWire.OllamaUrl(baseUrl, "/api/tags");
        try
        {
            using var response = await HTTPModelTransport.SendWithRedirectsAsync(
                client,
                (u, m, _) => new HttpRequestMessage(m, u),
                url,
                HttpMethod.Get,
                TimeSpan.FromSeconds(5),
                ct).ConfigureAwait(false);

            if ((int)response.StatusCode != 200) return Array.Empty<string>();
            await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            byte[] data = await HTTPModelTransport.ReadBytesAsync(stream, 8 * 1024 * 1024, TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("models", out var modelsProp) ||
                modelsProp.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            var result = new List<string>();
            foreach (var entry in modelsProp.EnumerateArray())
            {
                string? name = JsonHelper.GetString(entry, "name") ?? JsonHelper.GetString(entry, "model");
                if (name is not null) result.Add(name);
            }
            return result;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public static Task<IReadOnlyList<string>> OllamaModelsAsync(
        string baseUrl,
        HttpMessageHandler? messageHandler = null,
        CancellationToken ct = default) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            ? OllamaModelsAsync(uri, messageHandler, ct)
            : Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public static async Task<IReadOnlyList<string>> ListModelsAsync(
        HTTPModelConfig config,
        Uri? modelsUrl = null,
        HttpMessageHandler? messageHandler = null,
        CancellationToken ct = default)
    {
        if (config.EndpointValidationError() is { } problem &&
            (modelsUrl is null || modelsUrl.AbsoluteUri == GeminiModels.Catalog || problem != HTTPModelSessionError.MissingApiKey(config.ProviderName)))
        {
            throw new ModelListingError(problem.ErrorDescription);
        }

        var (initialUri, factory) = HTTPModelWire.ModelsRequestFactory(config, modelsUrl);
        using var client = CreateEphemeralClient(messageHandler, out _);
        TimeSpan timeout = TimeSpan.FromSeconds(15);

        var names = new HashSet<string>(StringComparer.Ordinal);
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        Uri page = initialUri;
        while (true)
        {
            var data = await FetchModelPageAsync(client, config, factory, page, timeout, ct).ConfigureAwait(false);
            if (HTTPModelWire.ModelNamesInListBody(data) is not { } batch)
                throw new ModelListingError($"{config.ProviderName} sent a model list Freefall couldn't read. Type the model name instead.");
            names.UnionWith(batch);
            if (initialUri.AbsoluteUri != GeminiModels.Catalog) break;
            using var body = JsonDocument.Parse(data);
            if (body.RootElement.ValueKind != JsonValueKind.Object ||
                !body.RootElement.TryGetProperty("nextPageToken", out var token) ||
                token.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(token.GetString())) break;
            string next = token.GetString()!;
            if (!seenTokens.Add(next))
                throw new ModelListingError("Google returned a repeated page of models. Please refresh the list.");
            // A server-supplied cursor is never interpreted as a URL or host.
            page = new Uri(GeminiModels.Catalog + "&pageToken=" + Uri.EscapeDataString(next));
        }
        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ThenBy(n => n, StringComparer.Ordinal).ToArray();
    }

    private static async Task<byte[]> FetchModelPageAsync(HttpClient client, HTTPModelConfig config,
        Func<Uri, HttpMethod, bool, HttpRequestMessage> factory, Uri initialUri,
        TimeSpan timeout, CancellationToken ct)
    {
        HttpResponseMessage response;
        Uri finalUri;
        try
        {
            (response, finalUri) = await HTTPModelTransport.SendWithRedirectsDetailedAsync(
                client, factory, initialUri, HttpMethod.Get, timeout, ct).ConfigureAwait(false);
        }
        catch (HTTPModelFailure failure)
        {
            throw new ModelListingError(HTTPModelErrors.Message(failure, config));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var mapped = HTTPModelErrors.ClassifyException(ex, ct);
            throw new ModelListingError(HTTPModelErrors.Message(mapped, config));
        }

        using (response)
        {
            byte[] data;
            try
            {
                await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                data = await HTTPModelTransport.ReadBytesAsync(stream, 8 * 1024 * 1024, timeout, ct).ConfigureAwait(false);
            }
            catch (HTTPModelFailure failure)
            {
                throw new ModelListingError(HTTPModelErrors.Message(failure, config));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var mapped = HTTPModelErrors.ClassifyException(ex, ct);
                throw new ModelListingError(HTTPModelErrors.Message(mapped, config));
            }

            int status = (int)response.StatusCode;
            if (status is < 200 or >= 300)
            {
                string body = Encoding.UTF8.GetString(data);
                throw new ModelListingError(HTTPModelErrors.ListingMessage(status, body, finalUri, config));
            }

            return data;
        }
    }

    public static Task<IReadOnlyList<string>> ListModelsAsync(
        HTTPModelConfig config,
        string? modelsUrl,
        HttpMessageHandler? messageHandler = null,
        CancellationToken ct = default)
    {
        Uri? parsedModelsUrl = null;
        if (modelsUrl is not null && !Uri.TryCreate(modelsUrl, UriKind.Absolute, out parsedModelsUrl))
        {
            throw new ModelListingError(HTTPModelSessionError.InvalidBaseUrl(config.ProviderName).ErrorDescription);
        }
        return ListModelsAsync(config, parsedModelsUrl, messageHandler, ct);
    }

    // MARK: Turns

    private HTTPModelConfig ValidConfig()
    {
        HTTPModelConfig config = _configProvider() ?? throw HTTPModelSessionError.NotConfigured;
        if (config.ValidationError() is { } problem) throw problem;
        return config;
    }

    private static string ModelKey(HTTPModelConfig config)
    {
        string host = config.ParsedBaseUri?.Host ?? "";
        return $"{config.Backend}|{host}|{config.Model}";
    }

    private HashSet<HTTPModelFeature> DisabledFeaturesLocked(HTTPModelConfig config)
    {
        string key = ModelKey(config);
        var disabled = new HashSet<HTTPModelFeature>();
        foreach (var kv in _rejectedFeatures)
        {
            if (kv.Value.Contains(key)) disabled.Add(kv.Key);
        }
        if (!config.SendsImages) disabled.Add(HTTPModelFeature.Images);
        return disabled;
    }

    private void StartNextTurnIfIdleLocked()
    {
        while (_active is null && _isRunning && _queue.Count > 0)
        {
            QueuedTurn next = _queue[0];
            _queue.RemoveAt(0);

            HTTPModelConfig config;
            try
            {
                config = ValidConfig();
            }
            catch (Exception ex)
            {
                string message = ex is HTTPModelSessionError se
                    ? se.ErrorDescription
                    : "Check the model settings in Freefall Settings.";
                _history = HTTPModelHistory.AppendingUser(next.Blocks, _history, compactOlderScreens: false);
                DeliverLaterLocked(FailureEvents(message, 0, new HTTPUsage()));
                continue;
            }

            BeginLocked(next, config);
        }
    }

    private void BeginLocked(QueuedTurn next, HTTPModelConfig config)
    {
        var disabled = DisabledFeaturesLocked(config);
        var blocks = disabled.Contains(HTTPModelFeature.Images)
            ? HTTPModelHistory.WithoutImages(next.Blocks)
            : next.Blocks;

        _history = HTTPModelHistory.AppendingUser(blocks, _history, config.CompactOlderScreens);
        _history = HTTPModelHistory.Trimmed(_history, HistoryTurnLimit, HistoryTrimTarget);
        _history = HTTPModelHistory.Budgeted(_history, config.EffectiveHistoryTokenBudget);

        var historyCopy = _history.ToList();
        var turn = new ActiveTurn(next.Id, config, disabled);
        _active = turn;

        var plan = new HTTPModelRequestPlan(config, historyCopy, disabled);
        var channel = Channel.CreateUnbounded<HTTPStreamEvent>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = true
        });

        CancellationToken turnToken = turn.Cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await _lease.WithClientAsync(async client =>
                {
                    await HTTPModelTransport.RunAsync(plan, client, ev => channel.Writer.TryWrite(ev), turnToken)
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        ulong turnId = turn.Id;
        PostToContext(() => _ = ConsumeTurnAsync(turnId, channel.Reader, turnToken));
    }

    private async Task ConsumeTurnAsync(ulong turnId, ChannelReader<HTTPStreamEvent> reader, CancellationToken ct)
    {
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(true))
            {
                while (reader.TryRead(out var ev))
                {
                    Receive(ev, turnId);
                }
            }
            StreamEnded(turnId, null);
        }
        catch (Exception ex)
        {
            StreamEnded(turnId, ex);
        }
    }

    private ActiveTurn? LiveTurnLocked(ulong turnId)
    {
        if (_active is null || _active.Id != turnId || _active.Finished) return null;
        return _active;
    }

    private void Receive(HTTPStreamEvent ev, ulong turnId)
    {
        lock (_gate)
        {
            if (LiveTurnLocked(turnId) is not { } turn) return;

            switch (ev)
            {
                case HTTPStreamEvent.Started:
                    if (!turn.MessageStarted)
                    {
                        turn.MessageStarted = true;
                        _outbox.Enqueue(new ClaudeEvent.MessageStart());
                    }
                    break;

                case HTTPStreamEvent.Text t:
                    if (!turn.MessageStarted)
                    {
                        turn.MessageStarted = true;
                        _outbox.Enqueue(new ClaudeEvent.MessageStart());
                    }
                    turn.Text.Append(t.Value);
                    _outbox.Enqueue(new ClaudeEvent.TextDelta(t.Value));
                    break;

                case HTTPStreamEvent.Usage u:
                    turn.Usage.Merge(u.Value);
                    break;

                case HTTPStreamEvent.StopReason sr:
                    turn.StopReason = sr.Reason;
                    break;

                case HTTPStreamEvent.FeatureRejected fr:
                    if (!_rejectedFeatures.TryGetValue(fr.Feature, out var keys))
                    {
                        keys = new HashSet<string>(StringComparer.Ordinal);
                        _rejectedFeatures[fr.Feature] = keys;
                    }
                    keys.Add(ModelKey(turn.Config));
                    turn.DisabledFeatures.Add(fr.Feature);
                    if (fr.Feature == HTTPModelFeature.Images)
                        _history = HTTPModelHistory.WithoutImages(_history);
                    break;

                case HTTPStreamEvent.Finished:
                    CompleteLocked(turn);
                    break;
            }
        }
        FlushOutbox();
    }

    private void StreamEnded(ulong turnId, Exception? error)
    {
        lock (_gate)
        {
            if (LiveTurnLocked(turnId) is not { } turn) return;
            FailLocked(turn, error ?? HTTPModelFailure.TruncatedInstance);
        }
        FlushOutbox();
    }

    private void CompleteLocked(ActiveTurn turn)
    {
        string text = turn.Text.ToString();
        if (text.Length == 0)
        {
            FailLocked(turn, new HTTPModelFailure.EmptyReply(turn.StopReason));
            return;
        }

        turn.Finished = true;
        _active = null;
        _history.Add(HTTPChatMessage.Assistant(text));

        bool hitLimit = turn.StopReason is "max_tokens" or "length";
        bool cutOffMidLine = hitLimit && !text.EndsWith('\n');
        if (turn.MessageStarted && !cutOffMidLine)
            _outbox.Enqueue(new ClaudeEvent.MessageStop());

        _outbox.Enqueue(new ClaudeEvent.Assistant(text, IsSynthetic: false));
        _outbox.Enqueue(new ClaudeEvent.Result(new TurnResult
        {
            IsError = false,
            Subtype = "success",
            Text = text,
            DurationMs = turn.DurationMs,
            InputTokens = turn.Usage.Input,
            OutputTokens = turn.Usage.Output,
            CacheReadTokens = turn.Usage.CacheRead,
            TerminalReason = cutOffMidLine ? TurnResult.OutputLimitReason : "completed"
        }));

        StartNextTurnIfIdleLocked();
    }

    private void FailLocked(ActiveTurn turn, Exception error)
    {
        turn.Finished = true;
        _active = null;
        CancelTurn(turn);

        Exception mapped = error is HTTPModelFailure or HTTPModelSessionError
            ? error
            : HTTPModelErrors.ClassifyException(error);
        string message = HTTPModelErrors.Message(mapped, turn.EffectiveConfig);

        string partial = turn.Text.ToString();
        if (partial.Length > 0)
            _history.Add(HTTPChatMessage.Assistant(partial));

        foreach (var ev in FailureEvents(message, turn.DurationMs, turn.Usage))
            _outbox.Enqueue(ev);

        StartNextTurnIfIdleLocked();
    }

    private static IReadOnlyList<ClaudeEvent> FailureEvents(string message, int durationMs, HTTPUsage usage) =>
        new ClaudeEvent[]
        {
            new ClaudeEvent.Assistant(message, IsSynthetic: true),
            new ClaudeEvent.Result(new TurnResult
            {
                IsError = true,
                Subtype = "error",
                Text = message,
                DurationMs = durationMs,
                InputTokens = usage.Input,
                OutputTokens = usage.Output,
                CacheReadTokens = usage.CacheRead,
                TerminalReason = TurnResult.ModelAPIErrorReason
            })
        };

    private static void CancelTurn(ActiveTurn turn)
    {
        try
        {
            turn.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void DropEverythingLocked()
    {
        if (_active is { } turn)
        {
            turn.Finished = true;
            CancelTurn(turn);
        }
        _active = null;
        _queue.Clear();
        _outbox.Clear();
        _history.Clear();
    }

    // MARK: Event delivery

    private void DeliverLaterLocked(IEnumerable<ClaudeEvent> events)
    {
        foreach (var ev in events)
            _outbox.Enqueue(ev);
        if (_flushScheduled) return;
        _flushScheduled = true;
        PostToContext(() =>
        {
            lock (_gate) _flushScheduled = false;
            FlushOutbox();
        });
    }

    private void FlushOutbox()
    {
        lock (_gate)
        {
            if (_isFlushing) return;
            _isFlushing = true;
        }

        try
        {
            while (true)
            {
                ClaudeEvent ev;
                lock (_gate)
                {
                    if (_outbox.Count == 0)
                    {
                        _isFlushing = false;
                        return;
                    }
                    ev = _outbox.Dequeue();
                }
                try
                {
                    EventHandler?.Invoke(ev);
                }
                catch (Exception ex)
                {
                    Trace.TraceError($"HTTPModelSession callback threw: {ex}");
                }
            }
        }
        finally
        {
            bool reschedule = false;
            lock (_gate)
            {
                if (_isFlushing)
                {
                    _isFlushing = false;
                    reschedule = _outbox.Count > 0;
                }
            }
            if (reschedule)
                PostToContext(FlushOutbox);
        }
    }

    private void PostToContext(Action action)
    {
        if (_syncContext is { } ctx)
        {
            try
            {
                ctx.Post(_ => action(), null);
                return;
            }
            catch
            {
                // Fall back to ThreadPool if the captured SynchronizationContext is unavailable.
            }
        }
        _ = Task.Run(action);
    }

    private sealed class HttpClientLease
    {
        private readonly HttpClient _client;
        private readonly bool _owned;
        private readonly object _lock = new();
        private int _users;
        private bool _retired;

        public HttpClientLease(HttpClient client, bool owned)
        {
            _client = client;
            _owned = owned;
        }

        public async Task WithClientAsync(Func<HttpClient, Task> body)
        {
            if (!CheckOut()) throw new OperationCanceledException();
            try
            {
                await body(_client).ConfigureAwait(false);
            }
            finally
            {
                CheckIn();
            }
        }

        public void Retire()
        {
            bool disposeNow;
            lock (_lock)
            {
                _retired = true;
                disposeNow = _users == 0 && _owned;
            }
            if (disposeNow) _client.Dispose();
        }

        private bool CheckOut()
        {
            lock (_lock)
            {
                if (_retired) return false;
                _users++;
                return true;
            }
        }

        private void CheckIn()
        {
            bool disposeNow;
            lock (_lock)
            {
                _users--;
                disposeNow = _retired && _users == 0 && _owned;
            }
            if (disposeNow) _client.Dispose();
        }
    }
}
