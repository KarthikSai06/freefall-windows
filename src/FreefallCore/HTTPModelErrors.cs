using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore;

/// <summary>
/// Optional parts of a request that some servers reject. Each one is dropped after a rejection:
/// the turn is retried once without it, and the session remembers that for the model.
/// </summary>
public enum HTTPModelFeature
{
    /// <summary>Anthropic <c>thinking</c> / <c>output_config</c>, Ollama <c>think: false</c>.</summary>
    ThinkingSetting,
    /// <summary>OpenAI-compatible <c>reasoning_effort</c>.</summary>
    ReasoningEffort,
    /// <summary>Screenshots (replaced by <see cref="HTTPModelHistory.ImageUnsupportedNote"/>).</summary>
    Images,
    /// <summary>The <c>max_tokens</c> field name (OpenAI-compatible APIs): <c>max_completion_tokens</c> is sent instead.</summary>
    MaxTokensField
}

/// <summary>Transport-level failure categories mapped to user-facing messages.</summary>
public enum TransportErrorKind
{
    CannotConnectToHost,
    TimedOut,
    NotConnectedToInternet,
    CannotFindHost,
    NetworkConnectionLost,
    SecureConnectionFailed,
    InsecureConnectionRequired,
    BadUrl,
    Cancelled,
    Other
}

/// <summary>Why a request failed (turned into a user-facing message by <see cref="HTTPModelErrors.Message(Exception, HTTPModelConfig)"/>).</summary>
public abstract class HTTPModelFailure : Exception, IEquatable<HTTPModelFailure>
{
    private HTTPModelFailure(string? message = null, Exception? inner = null)
        : base(message ?? nameof(HTTPModelFailure), inner)
    {
    }

    public sealed class Api : HTTPModelFailure, IEquatable<Api>
    {
        public int? Status { get; }
        public string? ErrorType { get; }
        public string? ApiMessage { get; }
        public int? Code { get; }

        public Api(int? status, string? type, string? message, int? code)
            : base(message ?? $"HTTP error {status?.ToString() ?? "-"}")
        {
            Status = status;
            ErrorType = type;
            ApiMessage = message;
            Code = code;
        }

        public bool Equals(Api? other) =>
            other is not null &&
            Status == other.Status &&
            ErrorType == other.ErrorType &&
            ApiMessage == other.ApiMessage &&
            Code == other.Code;

        public override bool Equals(HTTPModelFailure? other) => Equals(other as Api);
        public override bool Equals(object? obj) => Equals(obj as Api);
        public override int GetHashCode() => HashCode.Combine(typeof(Api), Status, ErrorType, ApiMessage, Code);
    }

    public sealed class Transport : HTTPModelFailure, IEquatable<Transport>
    {
        public TransportErrorKind Kind { get; }
        public string? Detail { get; }

        public Transport(TransportErrorKind kind, string? detail = null)
            : base(detail ?? kind.ToString())
        {
            Kind = kind;
            Detail = detail;
        }

        public bool Equals(Transport? other) =>
            other is not null && Kind == other.Kind && Detail == other.Detail;

        public override bool Equals(HTTPModelFailure? other) => Equals(other as Transport);
        public override bool Equals(object? obj) => Equals(obj as Transport);
        public override int GetHashCode() => HashCode.Combine(typeof(Transport), Kind, Detail);
    }

    public sealed class Truncated : HTTPModelFailure, IEquatable<Truncated>
    {
        public Truncated() : base("Stream truncated") { }
        public bool Equals(Truncated? other) => other is not null;
        public override bool Equals(HTTPModelFailure? other) => other is Truncated;
        public override bool Equals(object? obj) => obj is Truncated;
        public override int GetHashCode() => typeof(Truncated).GetHashCode();
    }

    public sealed class EmptyReply : HTTPModelFailure, IEquatable<EmptyReply>
    {
        public string? StopReason { get; }

        public EmptyReply(string? stopReason) : base($"Empty reply ({stopReason ?? "-"})")
        {
            StopReason = stopReason;
        }

        public bool Equals(EmptyReply? other) => other is not null && StopReason == other.StopReason;
        public override bool Equals(HTTPModelFailure? other) => Equals(other as EmptyReply);
        public override bool Equals(object? obj) => Equals(obj as EmptyReply);
        public override int GetHashCode() => HashCode.Combine(typeof(EmptyReply), StopReason);
    }

    public sealed class InvalidResponse : HTTPModelFailure, IEquatable<InvalidResponse>
    {
        public InvalidResponse() : base("Invalid response") { }
        public bool Equals(InvalidResponse? other) => other is not null;
        public override bool Equals(HTTPModelFailure? other) => other is InvalidResponse;
        public override bool Equals(object? obj) => obj is InvalidResponse;
        public override int GetHashCode() => typeof(InvalidResponse).GetHashCode();
    }

    public sealed class InvalidRequest : HTTPModelFailure, IEquatable<InvalidRequest>
    {
        public InvalidRequest() : base("Invalid request") { }
        public bool Equals(InvalidRequest? other) => other is not null;
        public override bool Equals(HTTPModelFailure? other) => other is InvalidRequest;
        public override bool Equals(object? obj) => obj is InvalidRequest;
        public override int GetHashCode() => typeof(InvalidRequest).GetHashCode();
    }

    public sealed class Redirected : HTTPModelFailure, IEquatable<Redirected>
    {
        public string? Host { get; }

        public Redirected(string? host) : base($"Redirected to {host ?? "another server"}")
        {
            Host = host;
        }

        public bool Equals(Redirected? other) => other is not null && Host == other.Host;
        public override bool Equals(HTTPModelFailure? other) => Equals(other as Redirected);
        public override bool Equals(object? obj) => Equals(obj as Redirected);
        public override int GetHashCode() => HashCode.Combine(typeof(Redirected), Host);
    }

    public static readonly Truncated TruncatedInstance = new();
    public static readonly InvalidResponse InvalidResponseInstance = new();
    public static readonly InvalidRequest InvalidRequestInstance = new();

    /// <summary>
    /// The optional request feature a 4xx response complains about, if <paramref name="plan"/> sent it:
    /// the thinking setting (<c>thinking</c> / <c>output_config</c> / Ollama <c>think</c>), <c>reasoning_effort</c>,
    /// images, or the <c>max_tokens</c> field name.
    /// </summary>
    public HTTPModelFeature? RejectedFeature(HTTPModelRequestPlan plan)
    {
        if (this is not Api { Status: int status, ApiMessage: var message }) return null;
        string lowered = (message ?? "").ToLowerInvariant();
        bool isRequestError = status == 400 || status == 422;

        if (isRequestError && plan.SendsMaxTokensField &&
            lowered.Contains("max_completion_tokens", StringComparison.Ordinal))
        {
            return HTTPModelFeature.MaxTokensField;
        }

        if (plan.SendsReasoningField && isRequestError &&
            (lowered.Contains("reasoning", StringComparison.Ordinal) ||
             lowered.Contains("think", StringComparison.Ordinal) ||
             lowered.Contains("budget", StringComparison.Ordinal)))
        {
            return HTTPModelFeature.ReasoningEffort;
        }

        if (plan.SendsThinkingField && status == 400 &&
            (lowered.Contains("think", StringComparison.Ordinal) ||
             lowered.Contains("output_config", StringComparison.Ordinal) ||
             lowered.Contains("effort", StringComparison.Ordinal)))
        {
            return HTTPModelFeature.ThinkingSetting;
        }

        if (plan.SendsImages && plan.Messages.Any(m => m.Images.Count > 0))
        {
            bool mentionsImages =
                lowered.Contains("image", StringComparison.Ordinal) ||
                lowered.Contains("vision", StringComparison.Ordinal) ||
                lowered.Contains("multimodal", StringComparison.Ordinal) ||
                lowered.Contains("multi-modal", StringComparison.Ordinal) ||
                lowered.Contains("content type", StringComparison.Ordinal);

            if (mentionsImages && status is 400 or 415 or 422)
                return HTTPModelFeature.Images;

            if (status == 404 && lowered.Contains("image input", StringComparison.Ordinal))
                return HTTPModelFeature.Images;

            var newestUser = plan.Messages.LastOrDefault(m => m.Role == HTTPChatMessage.MessageRole.User);
            bool newestUserHasImage = newestUser is not null && newestUser.Images.Count > 0;
            bool wantsString = lowered.Contains("must be a string", StringComparison.Ordinal) ||
                               (lowered.Contains("content", StringComparison.Ordinal) &&
                                lowered.Contains("string", StringComparison.Ordinal));
            if (newestUserHasImage && isRequestError && wantsString)
                return HTTPModelFeature.Images;
        }

        return null;
    }

    public abstract bool Equals(HTTPModelFailure? other);
    public override bool Equals(object? obj) => Equals(obj as HTTPModelFailure);
    public abstract override int GetHashCode();
}

public static class HTTPModelErrors
{
    private static readonly HashSet<string> SpecificErrorCodes = new(StringComparer.Ordinal)
    {
        "invalid_api_key",
        "model_not_found",
        "insufficient_quota",
        "rate_limit_exceeded",
        "context_length_exceeded"
    };

    // MARK: Parsing error bodies

    /// <summary>A failure for a non-2xx response.</summary>
    public static HTTPModelFailure Failure(int status, string body)
    {
        if ((JsonHelper.TryParseObject(body) ?? FirstJsonObjectInArray(body)) is { } obj &&
            Failure(obj, status) is { } failure)
        {
            return failure;
        }
        string trimmed = body.Trim();
        return new HTTPModelFailure.Api(status, null, trimmed.Length == 0 ? null : trimmed, null);
    }

    /// <summary>Gemini wraps its error bodies in an array: <c>[{"error":{…}}]</c>.</summary>
    public static JsonElement? FirstJsonObjectInArray(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                return item.ValueKind == JsonValueKind.Object ? item.Clone() : null;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts the error inside a JSON body: Anthropic, OpenAI, Gemini, OpenRouter, Ollama,
    /// MiniMax (<c>base_resp</c>), and generic <c>{"message"}</c> / <c>{"detail"}</c> shapes.
    /// </summary>
    public static HTTPModelFailure? Failure(JsonElement jsonObject, int? status)
    {
        if (jsonObject.ValueKind != JsonValueKind.Object) return null;

        if (jsonObject.TryGetProperty("error", out var errProp))
        {
            if (errProp.ValueKind == JsonValueKind.Object)
            {
                string? msg = JsonHelper.GetString(errProp, "message") ?? JsonHelper.GetString(jsonObject, "message");
                int? code = errProp.TryGetProperty("code", out var codeProp) ? JsonHelper.GetInt(codeProp) : null;
                return new HTTPModelFailure.Api(status, ErrorType(errProp), msg, code);
            }
            if (errProp.ValueKind == JsonValueKind.String)
            {
                string? topType = JsonHelper.GetString(jsonObject, "type");
                string? type = topType == "error" ? null : topType;
                return new HTTPModelFailure.Api(status, type, errProp.GetString(), null);
            }
        }

        if (jsonObject.TryGetProperty("base_resp", out var baseResp) &&
            baseResp.ValueKind == JsonValueKind.Object &&
            baseResp.TryGetProperty("status_code", out var scProp) &&
            JsonHelper.GetInt(scProp) is int baseCode &&
            baseCode != 0)
        {
            return new HTTPModelFailure.Api(status, null, JsonHelper.GetString(baseResp, "status_msg"), baseCode);
        }

        if (JsonHelper.GetString(jsonObject, "type") == "error")
        {
            return new HTTPModelFailure.Api(status, null, JsonHelper.GetString(jsonObject, "message"), null);
        }

        if (status is >= 400)
        {
            string? message = JsonHelper.GetString(jsonObject, "message") ?? JsonHelper.GetString(jsonObject, "detail");
            return new HTTPModelFailure.Api(status, null, message, null);
        }

        return null;
    }

    private static string? ErrorType(JsonElement error)
    {
        string? type = JsonHelper.GetString(error, "type");
        if (string.IsNullOrEmpty(type)) type = null;
        string? code = JsonHelper.GetString(error, "code");
        if (string.IsNullOrEmpty(code)) code = null;

        if (code is not null && (type is null || type == "invalid_request_error" || type == "error"))
        {
            if (SpecificErrorCodes.Contains(code) || type is null) return code;
        }
        return type ?? JsonHelper.GetString(error, "status");
    }

    /// <summary>True when a server message says the API key is wrong (Gemini answers a bad key with HTTP 400).</summary>
    public static bool MessageSaysKeyIsInvalid(string? message)
    {
        string lowered = (message ?? "").ToLowerInvariant();
        if (!lowered.Contains("api key", StringComparison.Ordinal) &&
            !lowered.Contains("api_key", StringComparison.Ordinal) &&
            !lowered.Contains("apikey", StringComparison.Ordinal))
        {
            return false;
        }

        string[] indicators =
        {
            "invalid", "not valid", "incorrect", "expired", "missing", "no auth", "revoked",
            "pass a valid", "provide a valid", "requires a valid"
        };
        return indicators.Any(ind => lowered.Contains(ind, StringComparison.Ordinal));
    }

    // MARK: User-facing messages

    /// <summary>A specific, actionable message for the user. Never contains the API key.</summary>
    public static string Message(Exception error, HTTPModelConfig config)
    {
        if (error is HTTPModelSessionError sessionError) return sessionError.ErrorDescription;
        if (error is HTTPModelFailure failure) return Message(failure, config);

        string? detail = SanitizedDetail(error.Message, config.ApiKey);
        return $"{config.ProviderName} failed." + (detail is not null ? $" Details: {detail}" : "");
    }

    /// <summary>A specific, actionable message for a failure. Never contains the API key.</summary>
    public static string Message(HTTPModelFailure failure, HTTPModelConfig config)
    {
        string provider = config.ProviderName;
        switch (failure)
        {
            case HTTPModelFailure.Api api:
                return ApiMessage(api.Status, api.ErrorType, api.ApiMessage, api.Code, config);

            case HTTPModelFailure.Transport transport:
                return TransportMessage(transport.Kind, config, transport.Detail);

            case HTTPModelFailure.Truncated:
                return $"{provider} closed the connection before the reply finished. Try again.";

            case HTTPModelFailure.EmptyReply empty:
                return empty.StopReason switch
                {
                    "max_tokens" or "length" =>
                        $"{config.Model} used up its {config.MaxTokens} output tokens without replying. Try again.",
                    "refusal" =>
                        $"{provider} declined to answer this request.",
                    _ =>
                        $"{config.Model} returned an empty reply. Try again."
                };

            case HTTPModelFailure.InvalidResponse:
                return $"{provider} sent a reply Freefall couldn't read. Check the base URL in Freefall Settings.";

            case HTTPModelFailure.InvalidRequest:
                return $"Freefall couldn't build the request for {provider}. Check the model settings in Freefall Settings.";

            case HTTPModelFailure.Redirected redirected:
            {
                string target = redirected.Host is { Length: > 0 } h ? $" ({h})" : "";
                return $"{provider} redirected the request to another server{target}. Freefall doesn't follow that, so your API key and screen stay private. Check the base URL in Freefall Settings.";
            }

            default:
                return $"{provider} failed.";
        }
    }

    /// <summary>A message for a failed model-list request (<c>HTTPModelSession.ListModelsAsync</c>).</summary>
    public static string ListingMessage(int status, string body, Uri? url, HTTPModelConfig config)
    {
        string provider = config.ProviderName;
        if (status == 404)
        {
            string path = url?.AbsolutePath ?? "";
            string location = string.IsNullOrEmpty(path) || path == "/" ? config.HostDescription : path;
            return $"{provider} doesn't offer a model list at {location} (404). Type the model name instead.";
        }
        if ((status == 401 || status == 403) && string.IsNullOrEmpty(config.TrimmedApiKey))
        {
            return HTTPModelSessionError.MissingApiKey(provider).ErrorDescription;
        }
        var failure = Failure(status, body);
        if (config.Backend == ModelBackend.Ollama)
        {
            return $"Ollama couldn't list its models (HTTP {status}). Check the Ollama URL in Freefall Settings.";
        }
        return Message(failure, config);
    }

    private static string ApiMessage(int? status, string? type, string? message, int? code, HTTPModelConfig config)
    {
        string provider = config.ProviderName;
        string model = config.Model;
        string? detail = SanitizedDetail(message, config.ApiKey);
        string details = detail is not null ? $" Details: {detail}" : "";

        if (config.Backend == ModelBackend.Ollama)
        {
            string lowered = (message ?? "").ToLowerInvariant();
            if (lowered.Contains("page not found", StringComparison.Ordinal))
            {
                return $"The server at {config.HostDescription} doesn't look like Ollama (no /api/chat). Check the Ollama URL in Freefall Settings.";
            }
            if (status == 404 || (lowered.Contains("not found", StringComparison.Ordinal) && lowered.Contains("model", StringComparison.Ordinal)))
            {
                return $"Ollama doesn't have {model}. Run: ollama pull {model}";
            }
            if (status == 401 || status == 403)
            {
                return $"Ollama needs you to sign in to use {model}. Run: ollama signin";
            }
            if (lowered.Contains("does not support", StringComparison.Ordinal) && lowered.Contains("image", StringComparison.Ordinal))
            {
                return $"{model} can't read screenshots. Pick a vision model, or set screenshots to Never in Freefall Settings.";
            }
            return $"Ollama couldn't run {model}." + details;
        }

        int? effective = EffectiveStatus(status, type, code);
        if ((effective == 400 || effective is null) && MessageSaysKeyIsInvalid(message))
            effective = 401;

        return effective switch
        {
            401 => $"{provider} rejected the API key (invalid api key). Check it in Freefall Settings.",
            403 => $"{provider} rejected the API key (invalid api key), or it isn't allowed to use {model}. Check it in Freefall Settings.",
            402 => $"{provider} says the account can't pay for {model} (402). Top up or check your plan, then try again." + details,
            404 => $"{provider} couldn't find the model \"{model}\" (404). Check the model name and base URL in Freefall Settings." + details,
            413 => $"The request was too large for {provider} (413). Start a new conversation, or use fewer screenshots." + details,
            429 => $"{provider} is rate limiting requests (429). Wait a moment, then try again." + details,
            529 => $"{provider} is overloaded right now. Try again in a moment.",
            503 => $"{provider} is temporarily unavailable (503). Try again in a moment.",
            504 => $"{provider} took too long to answer (504). Try again.",
            >= 500 and <= 599 => $"{provider} had a server error (HTTP {effective}). Try again in a moment." + details,
            400 => $"{provider} rejected the request (400)." + details,
            not null => $"{provider} returned an error (HTTP {effective})." + details,
            null => $"{provider} reported an error." + details
        };
    }

    /// <summary>The HTTP status that best describes an error, using the error type for in-stream errors.</summary>
    public static int? EffectiveStatus(int? status, string? type, int? code)
    {
        if (type == "overloaded_error") return 529;
        if (status is 401 or 403) return status;

        switch (type)
        {
            case "authentication_error": return 401;
            case "permission_error": return 403;
            case "billing_error": return 402;
            case "not_found_error": return 404;
            case "request_too_large": return 413;
            case "rate_limit_error": return 429;
            case "timeout_error": return 504;
            case "api_error": return status ?? 500;
            case "invalid_request_error": return status ?? 400;
            case "invalid_api_key":
            case "UNAUTHENTICATED": return 401;
            case "PERMISSION_DENIED": return 403;
            case "insufficient_quota": return 402;
            case "model_not_found":
            case "NOT_FOUND": return status ?? 404;
            case "rate_limit_exceeded":
            case "RESOURCE_EXHAUSTED": return 429;
            case "UNAVAILABLE": return status ?? 503;
            case "DEADLINE_EXCEEDED": return status ?? 504;
            case "INTERNAL": return status ?? 500;
            case "INVALID_ARGUMENT":
            case "FAILED_PRECONDITION":
            case "context_length_exceeded": return status ?? 400;
        }

        switch (code)
        {
            case 1004:
            case 2049: return 401;
            case 1008: return 402;
            case 1002:
            case 1039: return 429;
            case 1000:
            case 1001:
            case 1013: return status ?? 500;
            case 2013: return status ?? 400;
            case >= 400 and <= 599 when status is null: return code;
            default: return status;
        }
    }

    public static string TransportMessage(TransportErrorKind kind, HTTPModelConfig config, string? detail = null)
    {
        string provider = config.ProviderName;
        string host = config.HostDescription;
        int seconds = (int)Math.Round(config.RequestTimeout, MidpointRounding.AwayFromZero);
        bool ollama = config.Backend == ModelBackend.Ollama;

        switch (kind)
        {
            case TransportErrorKind.CannotConnectToHost when ollama && config.IsLoopbackHost:
            case TransportErrorKind.CannotFindHost when ollama && config.IsLoopbackHost:
                return "Ollama isn't running. Open the Ollama app or run: ollama serve";

            case TransportErrorKind.CannotConnectToHost when config.Backend == ModelBackend.OpenAI && config.IsLoopbackHost:
                return $"Couldn't connect to {provider} at {host}. Start its local server (in LM Studio: Developer tab, Start Server) and check the base URL in Freefall Settings.";

            case TransportErrorKind.CannotConnectToHost:
                return ollama
                    ? $"Couldn't connect to Ollama at {host}. Check that it's running and the URL in Freefall Settings."
                    : $"Couldn't connect to {host}. Check your internet connection and the base URL in Freefall Settings.";

            case TransportErrorKind.TimedOut:
                return ollama
                    ? $"Ollama didn't respond within {seconds} s. The model may still be loading; try again in a moment."
                    : $"{provider} didn't respond within {seconds} s. Check your internet connection and try again.";

            case TransportErrorKind.NotConnectedToInternet:
                return "You're offline. Check your internet connection and try again.";

            case TransportErrorKind.CannotFindHost:
                return $"Couldn't find {host}. Check your internet connection and the base URL in Freefall Settings.";

            case TransportErrorKind.NetworkConnectionLost:
                return $"The connection to {provider} was lost. Try again.";

            case TransportErrorKind.SecureConnectionFailed:
                return $"Couldn't make a secure connection to {host}. Check the base URL in Freefall Settings.";

            case TransportErrorKind.InsecureConnectionRequired:
                return $"{host} needs an https:// base URL. Fix it in Freefall Settings.";

            case TransportErrorKind.BadUrl:
                return $"The {provider} base URL isn't valid. Check it in Freefall Settings.";

            case TransportErrorKind.Cancelled:
                return $"The request to {provider} was cancelled.";

            default:
            {
                string? safeDetail = SanitizedDetail(detail, config.ApiKey);
                if (safeDetail is not null)
                {
                    string lowered = safeDetail.ToLowerInvariant();
                    if (lowered.Contains("auth", StringComparison.Ordinal) ||
                        lowered.Contains("login", StringComparison.Ordinal) ||
                        lowered.Contains("log in", StringComparison.Ordinal))
                    {
                        return $"Couldn't reach {provider}.";
                    }
                    return $"Couldn't reach {provider}: {safeDetail}";
                }
                return $"Couldn't reach {provider}.";
            }
        }
    }

    internal static Exception ClassifyException(Exception ex, CancellationToken callerToken = default)
    {
        if (ex is HTTPModelFailure failure) return failure;

        if (ex is OperationCanceledException)
        {
            return callerToken.IsCancellationRequested
                ? ex
                : new HTTPModelFailure.Transport(TransportErrorKind.TimedOut);
        }

        if (ex is TimeoutException)
            return new HTTPModelFailure.Transport(TransportErrorKind.TimedOut);

        if (ex is UriFormatException)
            return new HTTPModelFailure.Transport(TransportErrorKind.BadUrl);

        if (FindInner<AuthenticationException>(ex) is not null)
            return new HTTPModelFailure.Transport(TransportErrorKind.SecureConnectionFailed);

        if (FindInner<SocketException>(ex) is { } sock)
            return new HTTPModelFailure.Transport(MapSocketError(sock.SocketErrorCode), sock.Message);

        if (ex is HttpRequestException httpEx)
        {
            var kind = httpEx.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => TransportErrorKind.CannotFindHost,
                HttpRequestError.ConnectionError => TransportErrorKind.CannotConnectToHost,
                HttpRequestError.SecureConnectionError => TransportErrorKind.SecureConnectionFailed,
                HttpRequestError.ResponseEnded => TransportErrorKind.NetworkConnectionLost,
                HttpRequestError.InvalidResponse or HttpRequestError.HttpProtocolError => TransportErrorKind.NetworkConnectionLost,
                _ => TransportErrorKind.Other
            };
            return new HTTPModelFailure.Transport(kind, httpEx.Message);
        }

        if (ex is System.IO.IOException ioEx)
            return new HTTPModelFailure.Transport(TransportErrorKind.NetworkConnectionLost, ioEx.Message);

        return new HTTPModelFailure.Transport(TransportErrorKind.Other, ex.Message);
    }

    private static TransportErrorKind MapSocketError(SocketError error) => error switch
    {
        SocketError.ConnectionRefused => TransportErrorKind.CannotConnectToHost,
        SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => TransportErrorKind.CannotFindHost,
        SocketError.NetworkUnreachable or SocketError.NetworkDown => TransportErrorKind.NotConnectedToInternet,
        SocketError.HostUnreachable => TransportErrorKind.CannotConnectToHost,
        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown or SocketError.Disconnecting => TransportErrorKind.NetworkConnectionLost,
        SocketError.TimedOut => TransportErrorKind.TimedOut,
        _ => TransportErrorKind.Other
    };

    private static T? FindInner<T>(Exception ex) where T : Exception
    {
        Exception? cur = ex;
        while (cur is not null)
        {
            if (cur is T match) return match;
            cur = cur.InnerException;
        }
        return null;
    }

    // MARK: Secrets

    /// <summary>
    /// A short, single-line excerpt of a server message that is safe to show: HTML pages are dropped,
    /// the API key is redacted, and if the text still echoes 10+ consecutive characters of the key the detail is dropped.
    /// </summary>
    public static string? SanitizedDetail(string? message, string secret, int limit = 240)
    {
        string? raw = message?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        string lowered = raw.ToLowerInvariant();
        if (lowered.StartsWith("<!doctype", StringComparison.Ordinal) ||
            lowered.Contains("<html", StringComparison.Ordinal))
        {
            return null;
        }
        string collapsed = string.Join(" ", raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string? safe = Redacted(collapsed, secret);
        if (safe is null) return null;
        if (safe.Length > limit)
        {
            safe = limit <= 1 ? "…" : safe[..(limit - 1)] + "…";
        }
        return safe;
    }

    /// <summary><paramref name="text"/> with <paramref name="secret"/> replaced, or null if 10+ consecutive characters remain.</summary>
    public static string? Redacted(string text, string secret)
    {
        string key = secret.Trim();
        if (key.Length == 0) return text;
        string output = text.Replace(key, "[redacted]", StringComparison.Ordinal);
        const int window = 10;
        if (key.Length >= window)
        {
            for (int start = 0; start <= key.Length - window; start++)
            {
                if (output.Contains(key.Substring(start, window), StringComparison.Ordinal))
                    return null;
            }
        }
        return output;
    }
}

internal static class JsonHelper
{
    public static JsonElement? TryParseObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch
        {
            return null;
        }
    }

    public static string? GetString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (!obj.TryGetProperty(propertyName, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    public static int? GetInt(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Number) return null;
        if (element.TryGetInt32(out int i)) return i;
        if (element.TryGetInt64(out long l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        if (element.TryGetDouble(out double d) && double.IsFinite(d)) return (int)d;
        return null;
    }
}
