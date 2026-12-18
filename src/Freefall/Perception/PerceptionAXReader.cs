using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Freefall.Contracts;
using Freefall.SystemServices;
using FreefallCore;

namespace Freefall.Perception;

internal sealed record TraversalResult(IReadOnlyList<ResolvedElement> Elements, bool Truncated);

/// <summary>
/// Owns a dedicated MTA thread with CUIAutomation8 (250 ms timeouts, batched CacheRequest)
/// so UI Automation IPC never blocks the UI thread or thread pool.
/// </summary>
internal sealed class PerceptionAXWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private readonly HashSet<int> _preparedPids = new();
    private bool _disposed;

    private IUIAutomation2? _uia;
    private IUIAutomationTreeWalker? _controlWalker;
    private IUIAutomationCacheRequest? _fullCache;
    private IUIAutomationCacheRequest? _lightCache;

    public PerceptionAXWorker()
    {
        _thread = new Thread(RunWorkerLoop)
        {
            IsBackground = true,
            Name = "Freefall.Perception.UIA"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public Task<PerceptionAXAppState> ReadAppAsync(int pid, nint fgHwnd, string? windowClass, bool isSelfApp)
    {
        var tcs = new TaskCompletionSource<PerceptionAXAppState>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try
            {
                tcs.TrySetResult(ReadAppOnQueue(pid, fgHwnd, windowClass, isSelfApp));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    public Task<TraversalResult> TraverseAsync(
        PerceptionAXAppState appState,
        int targetPid,
        RectD displayFrame,
        IReadOnlyList<RectD> screenFrames,
        long deadlineTick,
        PerceptionCancelFlag cancel)
    {
        var tcs = new TaskCompletionSource<TraversalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() =>
        {
            try
            {
                if (_uia is null || _controlWalker is null || _fullCache is null || _lightCache is null)
                {
                    tcs.TrySetResult(new TraversalResult(Array.Empty<ResolvedElement>(), true));
                    return;
                }
                var traversal = new PerceptionAXTraversal(
                    _uia, _controlWalker, _fullCache, _lightCache,
                    appState, targetPid, displayFrame, screenFrames, deadlineTick, cancel);
                tcs.TrySetResult(traversal.Run());
            }
            catch
            {
                tcs.TrySetResult(new TraversalResult(Array.Empty<ResolvedElement>(), true));
            }
        });
        return tcs.Task;
    }

    public void Prepare(int pid, string? windowClass)
    {
        Enqueue(() => PrepareOnQueue(pid, windowClass, sleepOnNew: false));
    }

    public void Forget(int pid)
    {
        Enqueue(() => _preparedPids.Remove(pid));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
    }

    private void Enqueue(Action action)
    {
        if (_disposed) return;
        try { _queue.Add(action); } catch { }
    }

    private void RunWorkerLoop()
    {
        try
        {
            var comObj = new CUIAutomation8Class();
            _uia = (IUIAutomation2)comObj;
            _uia.put_ConnectionTimeout(250);
            _uia.put_TransactionTimeout(250);
            _uia.put_AutoSetFocus(false);
            _uia.get_ControlViewWalker(out _controlWalker);
            _fullCache = PerceptionAXSupport.CreateNodeCacheRequest(_uia, light: false);
            _lightCache = PerceptionAXSupport.CreateNodeCacheRequest(_uia, light: true);
        }
        catch
        {
            _uia = null;
        }

        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try { work(); } catch { }
        }
    }

    private bool PrepareOnQueue(int pid, string? windowClass, bool sleepOnNew)
    {
        if (pid <= 0 || _preparedPids.Contains(pid) || _uia is null)
            return false;

        if (windowClass is not null &&
            (windowClass.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
             windowClass.StartsWith("MozillaWindowClass", StringComparison.OrdinalIgnoreCase)))
        {
            _preparedPids.Add(pid);
            // Accessing an element from a Chromium/Electron HWND triggers BrowserAccessibilityManagerWin initialization
            nint fg = Win32Native.GetForegroundWindow();
            if (fg != nint.Zero)
            {
                if (_uia.ElementFromHandle(fg, out var root) == 0 && root is not null && _controlWalker is not null)
                {
                    _controlWalker.GetFirstChildElement(root, out _);
                }
            }
            if (sleepOnNew) Thread.Sleep(60);
            return true;
        }
        return false;
    }

    private PerceptionAXAppState ReadAppOnQueue(int pid, nint fgHwnd, string? windowClass, bool isSelfApp)
    {
        var state = new PerceptionAXAppState { PrimaryHwnd = fgHwnd };
        if (_uia is null || _fullCache is null || _lightCache is null)
        {
            state.Responsive = false;
            return state;
        }

        if (fgHwnd == nint.Zero || isSelfApp)
            return state;

        if (Win32Native.IsHungAppWindow(fgHwnd))
        {
            state.Responsive = false;
            return state;
        }

        PrepareOnQueue(pid, windowClass, sleepOnNew: true);

        state.WindowFrame = GetWindowRectPhysical(fgHwnd);
        state.WindowTitle = GetWindowTitle(fgHwnd);

        int hr = _uia.ElementFromHandleBuildCache(fgHwnd, _fullCache, out var fgEl);
        if (PerceptionAXSupport.IsTimeoutHr(hr))
        {
            state.Responsive = false;
            return state;
        }

        if (hr == 0 && fgEl is not null)
        {
            state.FocusedWindow = fgEl;
            state.FocusedWindowNode = PerceptionAXSupport.ReadCachedNode(fgEl, light: false, isInsideMenuBar: false);
            if (state.WindowFrame is null && state.FocusedWindowNode?.UsableFrame is { } f)
                state.WindowFrame = f;
            if (string.IsNullOrEmpty(state.WindowTitle))
                state.WindowTitle = state.FocusedWindowNode?.Title;
        }

        // Discover popup menus / owned auxiliary windows for this PID
        var gti = new Win32Native.GUITHREADINFO { cbSize = Marshal.SizeOf<Win32Native.GUITHREADINFO>() };
        uint fgThread = Win32Native.GetWindowThreadProcessId(fgHwnd, out _);
        nint menuOwner = fgThread != 0 && Win32Native.GetGUIThreadInfo(fgThread, ref gti) ? gti.hwndMenuOwner : nint.Zero;

        var popupHwnds = new List<nint>();
        var otherHwnds = new List<nint>();

        Win32Native.EnumWindows((hwnd, _) =>
        {
            if (hwnd == fgHwnd) return true;
            if (!Win32Native.IsWindowVisible(hwnd) || Win32Native.IsIconic(hwnd)) return true;
            if (IsWindowCloaked(hwnd)) return true;

            Win32Native.GetWindowThreadProcessId(hwnd, out int wPid);
            if (wPid == Environment.ProcessId) return true;

            string cls = GetWindowClass(hwnd);
            bool isPopupClass = cls is "#32768" or "ComboLBox" or "SysListView32";
            nint owner = Win32Native.GetWindow(hwnd, 4 /* GW_OWNER */);

            if (isPopupClass || (menuOwner != nint.Zero && (hwnd == menuOwner || owner == menuOwner)))
            {
                if (popupHwnds.Count < 4) popupHwnds.Add(hwnd);
                return true;
            }

            if (wPid == pid && otherHwnds.Count < 8)
            {
                // Owned popups / flyouts / auxiliary dialogs
                if (owner != nint.Zero)
                    otherHwnds.Add(hwnd);
            }
            return true;
        }, nint.Zero);

        foreach (nint pHwnd in popupHwnds)
        {
            if (_uia.ElementFromHandleBuildCache(pHwnd, _fullCache, out var pEl) == 0 && pEl is not null)
                state.PopupRoots.Add(pEl);
        }
        foreach (nint oHwnd in otherHwnds)
        {
            if (_uia.ElementFromHandleBuildCache(oHwnd, _fullCache, out var oEl) == 0 && oEl is not null)
                state.OtherWindows.Add(oEl);
        }

        int focusHr = _uia.GetFocusedElementBuildCache(_lightCache, out var focused);
        if (focusHr == 0 && focused is not null)
            state.FocusedElement = focused;
        else if (PerceptionAXSupport.IsTimeoutHr(focusHr))
            state.FocusedElement = null;

        return state;
    }

    private static RectD? GetWindowRectPhysical(nint hwnd)
    {
        if (Win32Native.DwmGetWindowAttribute(hwnd, Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32Native.RECT dwmRc, Marshal.SizeOf<Win32Native.RECT>()) == 0)
        {
            if (dwmRc.Width >= 1 && dwmRc.Height >= 1)
                return new RectD(dwmRc.Left, dwmRc.Top, dwmRc.Width, dwmRc.Height);
        }
        return null;
    }

    private static bool IsWindowCloaked(nint hwnd)
    {
        if (Win32Native.DwmGetWindowAttribute(hwnd, Win32Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0)
            return cloaked != 0;
        return false;
    }

    private static string GetWindowTitle(nint hwnd)
    {
        var sb = new System.Text.StringBuilder(256);
        int len = Win32Native.GetWindowTextW(hwnd, sb, sb.Capacity);
        return len > 0 ? PerceptionAXSupport.Clean(sb.ToString(), PerceptionAXSupport.TitleMaxLength) : "";
    }

    private static string GetWindowClass(nint hwnd)
    {
        var sb = new System.Text.StringBuilder(128);
        int len = Win32Native.GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : "";
    }
}

internal sealed class PerceptionAXTraversal
{
    private const int MaxDepth = 30;
    private const int MaxVisits = 4000;
    private const int MaxQueued = 12_000;
    private const int MaxTimeouts = 3;
    private const int MaxElements = 220;
    private const int MaxStaticTexts = 80;
    private const int MaxOpenMenuItems = 150;
    private const int LargeContainerThreshold = 40;
    private const int MaxLabelOwnerDistance = 3;
    private const double LineTolerance = 8.0;

    private readonly IUIAutomation2 _uia;
    private readonly IUIAutomationTreeWalker _walker;
    private readonly IUIAutomationCacheRequest _fullCache;
    private readonly IUIAutomationCacheRequest _lightCache;
    private readonly PerceptionAXAppState _state;
    private readonly int _targetPid;
    private readonly RectD _display;
    private readonly IReadOnlyList<RectD> _screens;
    private readonly long _deadlineTick;
    private readonly PerceptionCancelFlag _cancel;

    private readonly HashSet<RuntimeIdKey> _seen = new();
    private readonly List<QueueItem> _queue = new();
    private readonly List<PerceptionCandidate> _candidates = new();

    private int _head;
    private int _visits;
    private int _timeouts;
    private bool _truncated;
    private bool _sawFocusedElement;
    private int[]? _focusedRuntimeId;

    private sealed record QueueItem(
        IUIAutomationElement Element,
        int Depth,
        RectD Clip,
        RectD RootBounds,
        TraverseContext Context,
        TraverseFilter Filter,
        string? ParentLabel,
        int? LabelOwnerIndex,
        int OwnerDistance,
        bool LightRead,
        CachedNode? PrereadNode = null);

    public PerceptionAXTraversal(
        IUIAutomation2 uia,
        IUIAutomationTreeWalker walker,
        IUIAutomationCacheRequest fullCache,
        IUIAutomationCacheRequest lightCache,
        PerceptionAXAppState state,
        int targetPid,
        RectD display,
        IReadOnlyList<RectD> screens,
        long deadlineTick,
        PerceptionCancelFlag cancel)
    {
        _uia = uia;
        _walker = walker;
        _fullCache = fullCache;
        _lightCache = lightCache;
        _state = state;
        _targetPid = targetPid;
        _display = display;
        _screens = screens;
        _cancel = cancel;

        long minDeadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.050); // 50 ms floor
        _deadlineTick = Math.Max(deadlineTick, minDeadline);

        if (_state.FocusedElement is not null)
        {
            _state.FocusedElement.GetRuntimeId(out _focusedRuntimeId);
        }
    }

    public TraversalResult Run()
    {
        SeedRoots();
        Walk();
        AddFocusedElementIfMissed();
        return Finish();
    }

    private bool BudgetExhausted =>
        _cancel.IsCancelled ||
        _visits >= MaxVisits ||
        _timeouts >= MaxTimeouts ||
        Stopwatch.GetTimestamp() >= _deadlineTick;

    private void SeedRoots()
    {
        var union = _display;
        foreach (var s in _screens) union = union.Union(s);

        foreach (var popup in _state.PopupRoots)
        {
            Enqueue(new QueueItem(popup, 0, union, union, TraverseContext.Menu, TraverseFilter.None, null, null, 0, false));
        }

        if (_state.FocusedWindow is not null)
        {
            Enqueue(new QueueItem(
                _state.FocusedWindow, 0, _display, _display,
                TraverseContext.Window, TraverseFilter.None, null, null, 0, false,
                PrereadNode: _state.FocusedWindowNode));
        }

        foreach (var other in _state.OtherWindows)
        {
            Enqueue(new QueueItem(other, 0, union, union, TraverseContext.Window, TraverseFilter.AuxiliaryWindow, null, null, 0, false));
        }
    }

    private void Walk()
    {
        while (_head < _queue.Count)
        {
            if (BudgetExhausted)
            {
                _truncated = true;
                break;
            }

            var item = _queue[_head++];
            Visit(item);
        }
    }

    private void Visit(QueueItem item)
    {
        var node = item.PrereadNode;
        if (node is null)
        {
            bool useLight = item.LightRead || IsFocusedRuntimeId(item.Element);
            var req = useLight ? _lightCache : _fullCache;
            _visits++;
            int hr = item.Element.BuildUpdatedCache(req, out var updated);
            if (PerceptionAXSupport.IsTimeoutHr(hr))
            {
                _timeouts++;
                return;
            }
            if (hr != 0 || updated is null) return;
            node = PerceptionAXSupport.ReadCachedNode(updated, useLight, item.Context == TraverseContext.MenuBar);
            if (node is null) return;
        }

        string role = node.Role;
        string? subrole = node.Subrole;

        if (item.Filter == TraverseFilter.MenusOnly && role is not ("AXMenu" or "AXList"))
            return;

        if (item.Filter == TraverseFilter.AuxiliaryWindow &&
            role is not ("AXSheet" or "AXPopover" or "AXDrawer" or "AXDialog" or "AXWindow"))
            return;

        if (node.IsOffscreen && item.Depth > 0)
            return;

        bool isFocused = _focusedRuntimeId is not null
            ? MatchesFocusedRuntimeId(node.RuntimeId)
            : node.Focused;
        if (isFocused) _sawFocusedElement = true;

        RectD? visibleFrame = null;
        RectD childClip = item.Clip;
        if (node.UsableFrame is { } frame)
        {
            RectD bound = PerceptionAXSupport.FloatingRoles.Contains(role) ? item.RootBounds : item.Clip;
            var vis = frame.Intersection(bound);
            if (vis.IsEmpty || vis.Width < 1 || vis.Height < 1)
                return;
            visibleFrame = vis;
            childClip = PerceptionAXSupport.FloatingRoles.Contains(role)
                ? vis
                : (PerceptionAXSupport.ClippingRoles.Contains(role) ? item.Clip.Intersection(frame) : item.Clip);
        }
        else if (role == "AXMenu" || item.Filter == TraverseFilter.MenusOnly)
        {
            return;
        }

        string ownLabel = PerceptionAXSupport.Label(node);
        string? parentLabel = !string.IsNullOrEmpty(ownLabel) ? ownLabel : item.ParentLabel;
        int? ownerIndex = item.LabelOwnerIndex;
        int ownerDist = ownerIndex is not null ? item.OwnerDistance + 1 : 0;
        if (ownerDist > MaxLabelOwnerDistance) ownerIndex = null;

        string? value = node.Value;
        if (node.IsPartial && !node.IsPassword &&
            (role == "AXStaticText" || (role == "AXCell" && ownLabel.Length == 0) ||
             (visibleFrame is not null && PerceptionAXSupport.ValueRoles.Contains(role))))
        {
            _visits++;
            value = PerceptionAXSupport.ReadTextPatternPreview(item.Element);
        }

        bool descend = !PerceptionAXSupport.LeafRoles.Contains(role) && item.Depth < MaxDepth;
        var childContext = role == "AXMenuBar" ? TraverseContext.MenuBar
                         : role == "AXMenu" ? TraverseContext.Menu
                         : item.Context;
        var childFilter = TraverseFilter.None;
        bool childLight = role == "AXScrollArea";
        int? newOwner = ownerIndex;
        int newOwnerDist = ownerDist;

        if (role == "AXStaticText")
        {
            string text = !string.IsNullOrEmpty(value) ? value : ownLabel;
            if (PerceptionAXSupport.IsMeaningful(text))
            {
                if (ownerIndex is { } idx && _candidates[idx].Label.Length == 0)
                {
                    _candidates[idx].Label = text;
                }
                else if (visibleFrame is { } vf && !PerceptionAXSupport.IsDuplicate(text, item.ParentLabel))
                {
                    _candidates.Add(new PerceptionCandidate(
                        item.Element, role, subrole, text, null, vf,
                        node.Enabled, isFocused, node.Selected, false,
                        item.Context == TraverseContext.Menu, CandidateTier.Text, false, node.NativeWindowHandle));
                }
            }
            return;
        }

        if (PerceptionAXSupport.IsInteractive(role, subrole))
        {
            if (visibleFrame is not { } vf) return;

            if (role is "AXMenuItem" or "AXMenuBarItem")
            {
                // Skip empty menu separators unless they have children
                if (ownLabel.Length == 0 && !node.Expanded) return;
            }

            if (role == "AXTextField" && !isFocused && ownerIndex is { } idx && _candidates[idx].Label.Length == 0)
            {
                string val = value ?? "";
                if (PerceptionAXSupport.IsMeaningful(val))
                {
                    _candidates[idx].Label = val;
                    return;
                }
            }

            string finalLabel = ownLabel;
            if (finalLabel.Length == 0 && PerceptionAXSupport.ChildLabelRoles.Contains(role))
            {
                finalLabel = LabelFromChildren(item.Element) ?? "";
            }

            bool isMenuBarItem = item.Context == TraverseContext.MenuBar && role == "AXMenuBarItem";
            _candidates.Add(new PerceptionCandidate(
                item.Element, role, subrole, finalLabel, value, vf,
                node.Enabled, isFocused, node.Selected, isMenuBarItem,
                item.Context == TraverseContext.Menu, CandidateTier.Interactive, false, node.NativeWindowHandle));

            if (role is "AXMenuBarItem" or "AXMenuItem")
            {
                descend = (node.Selected || node.Expanded) && item.Depth < MaxDepth;
                childFilter = TraverseFilter.MenusOnly;
                childContext = TraverseContext.Menu;
            }
            else if (role is "AXPopUpButton" or "AXMenuButton" or "AXComboBox")
            {
                descend = node.Expanded && item.Depth < MaxDepth;
                childFilter = TraverseFilter.MenusOnly;
                childContext = TraverseContext.Menu;
            }
            else
            {
                descend = false;
            }
        }
        else if (role is "AXRow" or "AXHeading")
        {
            if (visibleFrame is { } vf)
            {
                int idx = _candidates.Count;
                bool needsLabel = ownLabel.Length == 0;
                _candidates.Add(new PerceptionCandidate(
                    item.Element, role, subrole, ownLabel, null, vf,
                    node.Enabled, isFocused, node.Selected, false,
                    item.Context == TraverseContext.Menu, CandidateTier.Structure, needsLabel, node.NativeWindowHandle));
                if (needsLabel)
                {
                    newOwner = idx;
                    newOwnerDist = 0;
                }
            }
        }
        else if (role == "AXCell")
        {
            string text = ownLabel.Length > 0 ? ownLabel : (value ?? "");
            if (PerceptionAXSupport.IsMeaningful(text))
            {
                if (ownerIndex is { } idx && _candidates[idx].Label.Length == 0)
                {
                    _candidates[idx].Label = text;
                }
                else if (visibleFrame is { } vf &&
                         !PerceptionAXSupport.IsDuplicate(text, item.ParentLabel) &&
                         !(ownerIndex is { } oi && PerceptionAXSupport.IsDuplicate(text, _candidates[oi].Label)))
                {
                    _candidates.Add(new PerceptionCandidate(
                        item.Element, role, subrole, text, null, vf,
                        node.Enabled, isFocused, node.Selected, false,
                        item.Context == TraverseContext.Menu, CandidateTier.Structure, false, node.NativeWindowHandle));
                }
            }
        }
        else if (role == "AXImage")
        {
            if (visibleFrame is { } vf && PerceptionAXSupport.IsMeaningful(ownLabel) &&
                !PerceptionAXSupport.IsDuplicate(ownLabel, item.ParentLabel))
            {
                _candidates.Add(new PerceptionCandidate(
                    item.Element, role, subrole, ownLabel, null, vf,
                    node.Enabled, isFocused, node.Selected, false,
                    item.Context == TraverseContext.Menu, CandidateTier.Structure, false, node.NativeWindowHandle));
            }
        }

        if (!descend) return;

        // Enumerate children using tree walker + cache request
        var children = ReadChildren(item.Element, childLight);
        bool isLargeContainer = children.Count > LargeContainerThreshold &&
                                role is "AXTable" or "AXList" or "AXOutline" or "AXGrid";

        foreach (var (childEl, childNode) in children)
        {
            if (isLargeContainer && childNode is not null && childNode.IsOffscreen)
                continue;

            if (_queue.Count - _head >= MaxQueued)
            {
                _truncated = true;
                break;
            }
            Enqueue(new QueueItem(
                childEl, item.Depth + 1, childClip, item.RootBounds,
                childContext, childFilter, parentLabel, newOwner, newOwnerDist, childLight, childNode));
        }
    }

    private List<(IUIAutomationElement El, CachedNode? Node)> ReadChildren(IUIAutomationElement parent, bool light)
    {
        var list = new List<(IUIAutomationElement, CachedNode?)>();
        var req = light ? _lightCache : _fullCache;
        int hr = _walker.GetFirstChildElementBuildCache(parent, req, out var child);
        if (PerceptionAXSupport.IsTimeoutHr(hr)) { _timeouts++; return list; }

        int count = 0;
        while (hr == 0 && child is not null && count < MaxQueued && !BudgetExhausted)
        {
            _visits++;
            var cached = PerceptionAXSupport.ReadCachedNode(child, light, false);
            list.Add((child, cached));
            count++;

            hr = _walker.GetNextSiblingElementBuildCache(child, req, out var next);
            if (PerceptionAXSupport.IsTimeoutHr(hr)) { _timeouts++; break; }
            child = next;
        }
        return list;
    }

    private string? LabelFromChildren(IUIAutomationElement root)
    {
        var q = new Queue<(IUIAutomationElement El, int Level)>();
        if (_walker.GetFirstChildElementBuildCache(root, _lightCache, out var first) != 0 || first is null)
            return null;

        var c = first;
        for (int i = 0; i < 4 && c is not null; i++)
        {
            q.Enqueue((c, 0));
            if (_walker.GetNextSiblingElementBuildCache(c, _lightCache, out var next) != 0) break;
            c = next;
        }

        int reads = 0;
        while (q.Count > 0 && reads < 6 && !BudgetExhausted)
        {
            var (el, level) = q.Dequeue();
            reads++;
            _visits++;
            var node = PerceptionAXSupport.ReadCachedNode(el, light: true, isInsideMenuBar: false);
            if (node is not null)
            {
                string cand = node.Role == "AXImage"
                    ? (node.Detail ?? node.Title ?? "")
                    : (node.Title ?? node.Detail ?? "");
                if (PerceptionAXSupport.IsMeaningful(cand))
                    return cand;
            }

            if (level < 1 && _walker.GetFirstChildElementBuildCache(el, _lightCache, out var gChild) == 0 && gChild is not null)
            {
                var gc = gChild;
                for (int j = 0; j < 3 && gc is not null; j++)
                {
                    q.Enqueue((gc, level + 1));
                    if (_walker.GetNextSiblingElementBuildCache(gc, _lightCache, out var next) != 0) break;
                    gc = next;
                }
            }
        }
        return null;
    }

    private void AddFocusedElementIfMissed()
    {
        if (_sawFocusedElement || _timeouts >= MaxTimeouts || _cancel.IsCancelled)
            return;
        var el = _state.FocusedElement;
        if (el is null) return;

        var node = PerceptionAXSupport.ReadCachedNode(el, light: true, isInsideMenuBar: false);
        if (node is null || node.UsableFrame is not { } frame) return;
        if (!PerceptionAXSupport.IsInteractive(node.Role, node.Subrole)) return;

        var bound = _state.WindowFrame ?? _display;
        var vis = frame.Intersection(bound);
        if (vis.IsEmpty) return;

        string? value = null;
        if (!node.IsPassword && PerceptionAXSupport.ValueRoles.Contains(node.Role))
            value = PerceptionAXSupport.ReadTextPatternPreview(el);

        _candidates.Add(new PerceptionCandidate(
            el, node.Role, node.Subrole, PerceptionAXSupport.Label(node), value, vis,
            node.Enabled, focused: true, node.Selected, false, false, CandidateTier.Interactive, false, node.NativeWindowHandle));
    }

    private TraversalResult Finish()
    {
        var usable = _candidates.Where(c => !(c.NeedsLabel && c.Label.Length == 0)).ToList();

        var menuBar = usable.Where(c => c.IsMenuBarItem).OrderBy(c => c.Frame.MinX).ToList();
        var openMenuAll = SortReadingOrder(usable.Where(c => c.InOpenMenu && !c.IsMenuBarItem).ToList());
        if (openMenuAll.Count > MaxOpenMenuItems) _truncated = true;
        var openMenu = openMenuAll.Take(MaxOpenMenuItems).ToList();

        var rest = SortReadingOrder(usable.Where(c => !c.InOpenMenu && !c.IsMenuBarItem).ToList());

        int budget = Math.Max(0, MaxElements - menuBar.Count - openMenu.Count);
        bool[] chosen = new bool[rest.Count];
        var seenRest = new HashSet<string>(StringComparer.Ordinal);
        int staticTexts = 0;

        bool PickPass(Func<PerceptionCandidate, bool> predicate)
        {
            for (int i = 0; i < rest.Count; i++)
            {
                if (chosen[i]) continue;
                var c = rest[i];
                if (!predicate(c)) continue;

                if (budget <= 0) { _truncated = true; return false; }
                if (!c.Focused && c.Tier == CandidateTier.Text && staticTexts >= MaxStaticTexts)
                {
                    _truncated = true;
                    continue;
                }

                string dedup = $"{c.Label.ToLowerInvariant()}|{(int)Math.Round(c.Frame.MinX)}|{(int)Math.Round(c.Frame.MinY)}|{(int)Math.Round(c.Frame.Width)}|{(int)Math.Round(c.Frame.Height)}";
                if (!seenRest.Add(dedup)) continue;

                chosen[i] = true;
                budget--;
                if (!c.Focused && c.Tier == CandidateTier.Text) staticTexts++;
            }
            return true;
        }

        if (PickPass(c => c.Focused) &&
            PickPass(c => c.Tier == CandidateTier.Interactive) &&
            PickPass(c => c.Tier == CandidateTier.Structure))
        {
            PickPass(c => c.Tier == CandidateTier.Text);
        }

        var ordered = new List<PerceptionCandidate>(menuBar.Count + openMenu.Count + rest.Count);
        ordered.AddRange(menuBar);
        ordered.AddRange(openMenu);
        for (int i = 0; i < rest.Count; i++)
        {
            if (chosen[i]) ordered.Add(rest[i]);
        }

        var resolved = new List<ResolvedElement>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var c = ordered[i];
            var info = new UIElementInfo(
                Id: i + 1,
                Role: c.Role,
                Subrole: c.Subrole,
                Label: c.Label,
                Value: c.Value,
                Frame: c.Frame,
                Enabled: c.Enabled,
                Focused: c.Focused,
                Selected: c.Selected,
                IsMenuBarItem: c.IsMenuBarItem);
            resolved.Add(new ResolvedElement(info, c.Element, c.Hwnd, _targetPid));
        }

        return new TraversalResult(resolved, _truncated);
    }

    private static List<PerceptionCandidate> SortReadingOrder(List<PerceptionCandidate> items)
    {
        if (items.Count <= 1) return items;
        var byY = items.OrderBy(c => c.Frame.MidY).ThenBy(c => c.Frame.MinX).ToList();
        var result = new List<PerceptionCandidate>(byY.Count);
        int start = 0;
        while (start < byY.Count)
        {
            double lineY = byY[start].Frame.MidY;
            int end = start + 1;
            while (end < byY.Count && byY[end].Frame.MidY - lineY <= LineTolerance)
                end++;
            var line = byY.GetRange(start, end - start).OrderBy(c => c.Frame.MinX);
            result.AddRange(line);
            start = end;
        }
        return result;
    }

    private void Enqueue(QueueItem item)
    {
        if (item.Element.GetRuntimeId(out int[]? rid) == 0 && rid is { Length: > 0 })
        {
            if (!_seen.Add(new RuntimeIdKey(rid)))
                return;
        }
        _queue.Add(item);
    }

    private bool IsFocusedRuntimeId(IUIAutomationElement el)
    {
        if (_focusedRuntimeId is null) return false;
        return el.GetRuntimeId(out int[]? rid) == 0 && MatchesFocusedRuntimeId(rid);
    }

    private bool MatchesFocusedRuntimeId(int[]? rid) =>
        _focusedRuntimeId is not null && rid is not null && rid.AsSpan().SequenceEqual(_focusedRuntimeId);
}
