using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallCore;

public enum ClaudeSessionErrorKind
{
    CliNotFound,
    LaunchFailed,
    NotRunning
}

public sealed class ClaudeSessionException : Exception
{
    public ClaudeSessionErrorKind Kind { get; }

    private ClaudeSessionException(ClaudeSessionErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    public static ClaudeSessionException CliNotFound() =>
        new(ClaudeSessionErrorKind.CliNotFound,
            "Claude Code CLI not found. Install Claude Code, then run claude auth login in Terminal.");

    public static ClaudeSessionException CliNotFound(string message) =>
        new(ClaudeSessionErrorKind.CliNotFound, message);

    public static ClaudeSessionException LaunchFailed(string detail) =>
        new(ClaudeSessionErrorKind.LaunchFailed,
            $"Couldn't start Claude Code: {detail}");

    internal static ClaudeSessionException LaunchFailed(string detail, Exception innerException) =>
        new(ClaudeSessionErrorKind.LaunchFailed,
            $"Couldn't start Claude Code: {detail}", innerException);

    public static ClaudeSessionException NotRunning() =>
        new(ClaudeSessionErrorKind.NotRunning,
            "Claude Code isn't running.");
}
