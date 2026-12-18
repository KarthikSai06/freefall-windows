using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Freefall.Contracts;
using Freefall.Perception;
using Freefall.SystemServices;

namespace Freefall.Actuation;

internal enum FieldSecurity
{
    NotSecure,
    Secure,
    Unknown
}

internal sealed record FocusedField(object? NativeElement, string? Role, FieldSecurity Security)
{
    public bool IsSameElement(FocusedField? other, IUIAutomation2? uia)
    {
        if (other is null) return false;
        if (NativeElement is null || other.NativeElement is null) return false;
        if (ReferenceEquals(NativeElement, other.NativeElement)) return true;
        if (uia is not null &&
            NativeElement is IUIAutomationElement a &&
            other.NativeElement is IUIAutomationElement b)
        {
            if (a.GetRuntimeId(out int[]? ra) == 0 && b.GetRuntimeId(out int[]? rb) == 0 &&
                ra is not null && rb is not null &&
                uia.CompareRuntimeIds(ra, rb, out bool same) == 0)
            {
                return same;
            }
        }
        return false;
    }
}

internal sealed record TextInsertionProbe(object NativeElement, int BaseLength);

internal enum LiveFrameOutcome
{
    Frame,
    Gone,
    Unavailable
}

internal readonly record struct LiveFrameResult(LiveFrameOutcome Outcome, FreefallCore.RectD Frame = default);

internal enum PressOutcome
{
    Performed,
    Unsupported,
    Failed
}

internal static class ActuationAX
{
    private static readonly ThreadLocal<IUIAutomation2?> ThreadUia = new(() =>
    {
        try
        {
            var uia = (IUIAutomation2)new CUIAutomation8Class();
            uia.put_ConnectionTimeout(300);
            uia.put_TransactionTimeout(300);
            uia.put_AutoSetFocus(false);
            return uia;
        }
        catch
        {
            return null;
        }
    });

    public static IUIAutomation2? GetThreadUia() => ThreadUia.Value;

    public static Task<LiveFrameResult> CurrentFrameAsync(object? nativeElement)
    {
        if (nativeElement is not IUIAutomationElement el)
            return Task.FromResult(new LiveFrameResult(LiveFrameOutcome.Unavailable));

        return RunOnMtaAsync(() =>
        {
            try
            {
                int hr = el.get_CurrentBoundingRectangle(out Win32Native.RECT rc);
                if (hr == 0 && rc.Width > 0 && rc.Height > 0 &&
                    Math.Abs(rc.Left) < 100_000 && Math.Abs(rc.Top) < 100_000)
                {
                    return new LiveFrameResult(LiveFrameOutcome.Frame, new FreefallCore.RectD(rc.Left, rc.Top, rc.Width, rc.Height));
                }
                if (hr == UiaIds.UiaElementNotAvailableHResult)
                    return new LiveFrameResult(LiveFrameOutcome.Gone);
                return new LiveFrameResult(LiveFrameOutcome.Unavailable);
            }
            catch
            {
                return new LiveFrameResult(LiveFrameOutcome.Unavailable);
            }
        });
    }

    public static Task<PressOutcome> PressAsync(object? nativeElement)
    {
        if (nativeElement is not IUIAutomationElement el)
            return Task.FromResult(PressOutcome.Unsupported);

        return RunOnMtaAsync(() =>
        {
            try
            {
                Guid invokeIid = new("fb377fbe-8ea6-46d5-9c73-6499642d3059");
                if (el.GetCurrentPatternAs(UiaIds.InvokePatternId, ref invokeIid, out object? invObj) == 0 &&
                    invObj is IUIAutomationInvokePattern invoke)
                {
                    return invoke.Invoke() == 0 ? PressOutcome.Performed : PressOutcome.Failed;
                }

                Guid expandIid = new("619be086-1f4e-4ee4-bafa-210128738730");
                if (el.GetCurrentPatternAs(UiaIds.ExpandCollapsePatternId, ref expandIid, out object? ecObj) == 0 &&
                    ecObj is IUIAutomationExpandCollapsePattern ec)
                {
                    return ec.Expand() == 0 ? PressOutcome.Performed : PressOutcome.Failed;
                }

                Guid toggleIid = new("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70");
                if (el.GetCurrentPatternAs(UiaIds.TogglePatternId, ref toggleIid, out object? togObj) == 0 &&
                    togObj is IUIAutomationTogglePattern tog)
                {
                    return tog.Toggle() == 0 ? PressOutcome.Performed : PressOutcome.Failed;
                }

                Guid selIid = new("a8efa66a-0fda-421a-9194-38021f3578ea");
                if (el.GetCurrentPatternAs(UiaIds.SelectionItemPatternId, ref selIid, out object? selObj) == 0 &&
                    selObj is IUIAutomationSelectionItemPattern sel)
                {
                    return sel.Select() == 0 ? PressOutcome.Performed : PressOutcome.Failed;
                }

                return PressOutcome.Unsupported;
            }
            catch
            {
                return PressOutcome.Failed;
            }
        });
    }

    public static Task<FocusedField> FocusedFieldAsync()
    {
        nint fg = Win32Native.GetForegroundWindow();
        int ownPid = Environment.ProcessId;
        if (fg != nint.Zero)
        {
            Win32Native.GetWindowThreadProcessId(fg, out int pid);
            if (pid == ownPid)
                return Task.FromResult(new FocusedField(null, null, FieldSecurity.NotSecure));
        }

        return RunOnMtaAsync(() =>
        {
            var uia = GetThreadUia();
            if (uia is null)
                return new FocusedField(null, null, FieldSecurity.Unknown);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                uint timeout = attempt == 0 ? 300u : 1000u;
                uia.put_ConnectionTimeout(timeout);
                uia.put_TransactionTimeout(timeout);

                int hr = uia.GetFocusedElement(out var el);
                if (PerceptionAXSupport.IsTimeoutHr(hr))
                    continue;

                if (hr != 0 || el is null)
                    return new FocusedField(null, null, FieldSecurity.Unknown);

                el.get_CurrentProcessId(out int elPid);
                if (elPid == ownPid)
                    return new FocusedField(null, null, FieldSecurity.Unknown);

                int ctHr = el.get_CurrentControlType(out int ct);
                if (PerceptionAXSupport.IsTimeoutHr(ctHr))
                    continue;
                if (ctHr != 0)
                    return new FocusedField(el, null, FieldSecurity.Unknown);

                el.get_CurrentIsPassword(out bool isPwdProp);
                el.get_CurrentNativeWindowHandle(out nint hwnd);
                el.get_CurrentAriaRole(out string? ariaRole);
                el.get_CurrentLocalizedControlType(out string? locType);
                el.get_CurrentFrameworkId(out string? frameworkId);

                var (role, subrole) = PerceptionAXSupport.MapControlType(
                    ct, ariaRole, locType, isPwdProp, false, false, false, frameworkId);

                bool isSecure = PerceptionAXSupport.IsSecure(role, subrole, isPwdProp, hwnd);
                return new FocusedField(el, role, isSecure ? FieldSecurity.Secure : FieldSecurity.NotSecure);
            }

            return new FocusedField(null, null, FieldSecurity.Unknown);
        });
    }

    public static Task<TextInsertionProbe?> FocusedTextProbeAsync()
    {
        return RunOnMtaAsync<TextInsertionProbe?>(() =>
        {
            var uia = GetThreadUia();
            if (uia is null) return null;
            if (uia.GetFocusedElement(out var el) != 0 || el is null) return null;
            int? len = ReadTextLength(el);
            return len is { } l ? new TextInsertionProbe(el, l) : null;
        });
    }

    public static async Task WaitForInsertionAsync(int insertedUtf16Length, TextInsertionProbe probe, TimeSpan timeout)
    {
        if (probe.NativeElement is not IUIAutomationElement el)
        {
            await Task.Delay(timeout);
            return;
        }

        int neededDelta = Math.Max(1, insertedUtf16Length / 2);
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < timeout)
        {
            int? current = await RunOnMtaAsync(() => ReadTextLength(el));
            if (current is { } len && len - probe.BaseLength >= neededDelta)
            {
                await Task.Delay(100); // pasteRestoreGrace
                return;
            }
            await Task.Delay(50);
        }
    }

    private static int? ReadTextLength(IUIAutomationElement el)
    {
        try
        {
            Guid textIid = new("32eba289-3583-42c9-9c59-3b6d9a1e9b6a");
            if (el.GetCurrentPatternAs(UiaIds.TextPatternId, ref textIid, out object? tpObj) == 0 &&
                tpObj is IUIAutomationTextPattern tp &&
                tp.get_DocumentRange(out var range) == 0 && range is not null &&
                range.GetText(100_000, out string? txt) == 0 && txt is not null)
            {
                return txt.Length;
            }

            Guid valIid = new("a94cd8b1-0844-4cd6-9d2d-640537ab39e9");
            if (el.GetCurrentPatternAs(UiaIds.ValuePatternId, ref valIid, out object? vpObj) == 0 &&
                vpObj is IUIAutomationValuePattern vp &&
                vp.get_CurrentValue(out string? val) == 0 && val is not null)
            {
                return val.Length;
            }
        }
        catch { }
        return null;
    }

    private static Task<T> RunOnMtaAsync<T>(Func<T> func)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            return Task.FromResult(func());

        return Task.Run(func); // .NET ThreadPool threads default to MTA
    }
}
