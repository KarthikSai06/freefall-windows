using System;
using System.Runtime.InteropServices;
using Freefall.SystemServices;

namespace Freefall.Perception;

/// <summary>
/// Direct COM bindings for Windows UI Automation (CUIAutomation8 / IUIAutomation2) matching Windows Kits 10 SDK.
/// Allows bulk IUIAutomationCacheRequest traversal and 250 ms timeouts on a dedicated MTA thread.
/// </summary>
internal static class UiaIds
{
    // Patterns
    public const int InvokePatternId = 10000;
    public const int SelectionPatternId = 10001;
    public const int ValuePatternId = 10002;
    public const int RangeValuePatternId = 10003;
    public const int ScrollPatternId = 10004;
    public const int ExpandCollapsePatternId = 10005;
    public const int GridPatternId = 10006;
    public const int SelectionItemPatternId = 10010;
    public const int TextPatternId = 10014;
    public const int TogglePatternId = 10015;
    public const int LegacyIAccessiblePatternId = 10018;
    public const int VirtualizedItemPatternId = 10020;

    // Properties
    public const int BoundingRectanglePropertyId = 30001;
    public const int ProcessIdPropertyId = 30002;
    public const int ControlTypePropertyId = 30003;
    public const int LocalizedControlTypePropertyId = 30004;
    public const int NamePropertyId = 30005;
    public const int HasKeyboardFocusPropertyId = 30008;
    public const int IsKeyboardFocusablePropertyId = 30009;
    public const int IsEnabledPropertyId = 30010;
    public const int HelpTextPropertyId = 30013;
    public const int IsPasswordPropertyId = 30019;
    public const int NativeWindowHandlePropertyId = 30020;
    public const int IsOffscreenPropertyId = 30022;
    public const int FrameworkIdPropertyId = 30024;
    public const int ValueValuePropertyId = 30045;
    public const int ExpandCollapseStatePropertyId = 30070;
    public const int SelectionItemIsSelectedPropertyId = 30079;
    public const int ToggleStatePropertyId = 30086;
    public const int AriaRolePropertyId = 30101;
    public const int AriaPropertiesPropertyId = 30102;

    // ControlTypes
    public const int ButtonControlTypeId = 50000;
    public const int CalendarControlTypeId = 50001;
    public const int CheckBoxControlTypeId = 50002;
    public const int ComboBoxControlTypeId = 50003;
    public const int EditControlTypeId = 50004;
    public const int HyperlinkControlTypeId = 50005;
    public const int ImageControlTypeId = 50006;
    public const int ListItemControlTypeId = 50007;
    public const int ListControlTypeId = 50008;
    public const int MenuControlTypeId = 50009;
    public const int MenuBarControlTypeId = 50010;
    public const int MenuItemControlTypeId = 50011;
    public const int ProgressBarControlTypeId = 50012;
    public const int RadioButtonControlTypeId = 50013;
    public const int ScrollBarControlTypeId = 50014;
    public const int SliderControlTypeId = 50015;
    public const int SpinnerControlTypeId = 50016;
    public const int StatusBarControlTypeId = 50017;
    public const int TabControlTypeId = 50018;
    public const int TabItemControlTypeId = 50019;
    public const int TextControlTypeId = 50020;
    public const int ToolBarControlTypeId = 50021;
    public const int ToolTipControlTypeId = 50022;
    public const int TreeControlTypeId = 50023;
    public const int TreeItemControlTypeId = 50024;
    public const int CustomControlTypeId = 50025;
    public const int GroupControlTypeId = 50026;
    public const int ThumbControlTypeId = 50027;
    public const int DataGridControlTypeId = 50028;
    public const int DataItemControlTypeId = 50029;
    public const int DocumentControlTypeId = 50030;
    public const int SplitButtonControlTypeId = 50031;
    public const int WindowControlTypeId = 50032;
    public const int PaneControlTypeId = 50033;
    public const int HeaderControlTypeId = 50034;
    public const int HeaderItemControlTypeId = 50035;
    public const int TableControlTypeId = 50036;
    public const int TitleBarControlTypeId = 50037;
    public const int SeparatorControlTypeId = 50038;
    public const int SemanticZoomControlTypeId = 50039;
    public const int AppBarControlTypeId = 50040;

    // HRESULTs
    public const int UiaTimeoutHResult = unchecked((int)0x80131505);
    public const int UiaElementNotAvailableHResult = unchecked((int)0x80040201);
    public const int UiaElementNotEnabledHResult = unchecked((int)0x80040200);
    public const int RpcTimeoutHResult = unchecked((int)0x8001011F);
}

internal enum TreeScope
{
    Element = 0x1,
    Children = 0x2,
    Descendants = 0x4,
    Parent = 0x8,
    Ancestors = 0x10,
    Subtree = 0x7
}

internal enum AutomationElementMode
{
    None = 0,
    Full = 1
}

internal enum ExpandCollapseState
{
    Collapsed = 0,
    Expanded = 1,
    PartiallyExpanded = 2,
    LeafNode = 3
}

internal enum ToggleState
{
    Off = 0,
    On = 1,
    Indeterminate = 2
}

[ComImport]
[Guid("e22ad333-b25f-460c-83d0-0581107395c9")]
internal class CUIAutomation8Class { }

[ComImport]
[Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation
{
    [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, [MarshalAs(UnmanagedType.Bool)] out bool areSame);
    [PreserveSig] int CompareRuntimeIds([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] runtimeId1, [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] runtimeId2, [MarshalAs(UnmanagedType.Bool)] out bool areSame);
    [PreserveSig] int GetRootElement(out IUIAutomationElement? root);
    [PreserveSig] int ElementFromHandle(nint hwnd, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromPoint(Win32Native.POINT pt, out IUIAutomationElement? element);
    [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
    [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? root);
    [PreserveSig] int ElementFromHandleBuildCache(nint hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromPointBuildCache(Win32Native.POINT pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int CreateTreeWalker(IUIAutomationCondition pCondition, out IUIAutomationTreeWalker? walker);
    [PreserveSig] int get_ControlViewWalker(out IUIAutomationTreeWalker? walker);
    [PreserveSig] int get_ContentViewWalker(out IUIAutomationTreeWalker? walker);
    [PreserveSig] int get_RawViewWalker(out IUIAutomationTreeWalker? walker);
    [PreserveSig] int get_RawViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int get_ControlViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int get_ContentViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest? cacheRequest);
    [PreserveSig] int CreateTrueCondition(out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateFalseCondition(out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreatePropertyConditionEx(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, int flags, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndConditionFromArray(nint conditions, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndConditionFromNativeArray(nint conditions, int conditionCount, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrConditionFromArray(nint conditions, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrConditionFromNativeArray(nint conditions, int conditionCount, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateNotCondition(IUIAutomationCondition condition, out IUIAutomationCondition? newCondition);
    [PreserveSig] int AddAutomationEventHandler(int eventId, IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler);
    [PreserveSig] int RemoveAutomationEventHandler(int eventId, IUIAutomationElement element, nint handler);
    [PreserveSig] int AddPropertyChangedEventHandlerNativeArray(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler, nint propertyArray, int propertyCount);
    [PreserveSig] int AddPropertyChangedEventHandler(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler, nint propertyArray);
    [PreserveSig] int RemovePropertyChangedEventHandler(IUIAutomationElement element, nint handler);
    [PreserveSig] int AddStructureChangedEventHandler(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler);
    [PreserveSig] int RemoveStructureChangedEventHandler(IUIAutomationElement element, nint handler);
    [PreserveSig] int AddFocusChangedEventHandler(IUIAutomationCacheRequest? cacheRequest, nint handler);
    [PreserveSig] int RemoveFocusChangedEventHandler(nint handler);
    [PreserveSig] int RemoveAllEventHandlers();
    [PreserveSig] int IntNativeArrayToSafeArray(nint array, int arrayCount, out nint safeArray);
    [PreserveSig] int IntSafeArrayToNativeArray(nint intArray, out nint array, out int arrayCount);
    [PreserveSig] int RectToVariant(Win32Native.RECT rc, [MarshalAs(UnmanagedType.Struct)] out object var);
    [PreserveSig] int VariantToRect([MarshalAs(UnmanagedType.Struct)] object var, out Win32Native.RECT rc);
    [PreserveSig] int SafeArrayToRectNativeArray(nint rects, out nint rectArray, out int rectArrayCount);
    [PreserveSig] int CreateProxyFactoryEntry(nint factory, out nint factoryEntry);
    [PreserveSig] int get_ProxyFactoryMapping(out nint factoryMapping);
    [PreserveSig] int GetPropertyProgrammaticName(int property, [MarshalAs(UnmanagedType.BStr)] out string name);
    [PreserveSig] int GetPatternProgrammaticName(int pattern, [MarshalAs(UnmanagedType.BStr)] out string name);
    [PreserveSig] int PollForPotentialSupportedPatterns(IUIAutomationElement pElement, out nint patternIds, out nint patternNames);
    [PreserveSig] int PollForPotentialSupportedProperties(IUIAutomationElement pElement, out nint propertyIds, out nint propertyNames);
    [PreserveSig] int CheckNotSupported([MarshalAs(UnmanagedType.Struct)] object value, [MarshalAs(UnmanagedType.Bool)] out bool isNotSupported);
    [PreserveSig] int get_ReservedNotSupportedValue([MarshalAs(UnmanagedType.IUnknown)] out object notSupportedValue);
    [PreserveSig] int get_ReservedMixedAttributeValue([MarshalAs(UnmanagedType.IUnknown)] out object mixedAttributeValue);
    [PreserveSig] int ElementFromIAccessible(nint accessible, int childId, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromIAccessibleBuildCache(nint accessible, int childId, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
}

[ComImport]
[Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation2
{
    [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, [MarshalAs(UnmanagedType.Bool)] out bool areSame);
    [PreserveSig] int CompareRuntimeIds([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] runtimeId1, [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] runtimeId2, [MarshalAs(UnmanagedType.Bool)] out bool areSame);
    [PreserveSig] int GetRootElement(out IUIAutomationElement? root);
    [PreserveSig] int ElementFromHandle(nint hwnd, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromPoint(Win32Native.POINT pt, out IUIAutomationElement? element);
    [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
    [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? root);
    [PreserveSig] int ElementFromHandleBuildCache(nint hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromPointBuildCache(Win32Native.POINT pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int CreateTreeWalker(IUIAutomationCondition pCondition, out IUIAutomationTreeWalker? walker);
    [PreserveSig] int get_ControlViewWalker(out IUIAutomationTreeWalker? walker);
    [PreserveSig] int get_ContentViewWalker(out IUIAutomationTreeWalker? walker);
    [PreserveSig] int get_RawViewWalker(out IUIAutomationTreeWalker? walker);
    [PreserveSig] int get_RawViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int get_ControlViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int get_ContentViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest? cacheRequest);
    [PreserveSig] int CreateTrueCondition(out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateFalseCondition(out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreatePropertyConditionEx(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, int flags, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndConditionFromArray(nint conditions, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndConditionFromNativeArray(nint conditions, int conditionCount, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrConditionFromArray(nint conditions, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrConditionFromNativeArray(nint conditions, int conditionCount, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateNotCondition(IUIAutomationCondition condition, out IUIAutomationCondition? newCondition);
    [PreserveSig] int AddAutomationEventHandler(int eventId, IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler);
    [PreserveSig] int RemoveAutomationEventHandler(int eventId, IUIAutomationElement element, nint handler);
    [PreserveSig] int AddPropertyChangedEventHandlerNativeArray(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler, nint propertyArray, int propertyCount);
    [PreserveSig] int AddPropertyChangedEventHandler(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler, nint propertyArray);
    [PreserveSig] int RemovePropertyChangedEventHandler(IUIAutomationElement element, nint handler);
    [PreserveSig] int AddStructureChangedEventHandler(IUIAutomationElement element, TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler);
    [PreserveSig] int RemoveStructureChangedEventHandler(IUIAutomationElement element, nint handler);
    [PreserveSig] int AddFocusChangedEventHandler(IUIAutomationCacheRequest? cacheRequest, nint handler);
    [PreserveSig] int RemoveFocusChangedEventHandler(nint handler);
    [PreserveSig] int RemoveAllEventHandlers();
    [PreserveSig] int IntNativeArrayToSafeArray(nint array, int arrayCount, out nint safeArray);
    [PreserveSig] int IntSafeArrayToNativeArray(nint intArray, out nint array, out int arrayCount);
    [PreserveSig] int RectToVariant(Win32Native.RECT rc, [MarshalAs(UnmanagedType.Struct)] out object var);
    [PreserveSig] int VariantToRect([MarshalAs(UnmanagedType.Struct)] object var, out Win32Native.RECT rc);
    [PreserveSig] int SafeArrayToRectNativeArray(nint rects, out nint rectArray, out int rectArrayCount);
    [PreserveSig] int CreateProxyFactoryEntry(nint factory, out nint factoryEntry);
    [PreserveSig] int get_ProxyFactoryMapping(out nint factoryMapping);
    [PreserveSig] int GetPropertyProgrammaticName(int property, [MarshalAs(UnmanagedType.BStr)] out string name);
    [PreserveSig] int GetPatternProgrammaticName(int pattern, [MarshalAs(UnmanagedType.BStr)] out string name);
    [PreserveSig] int PollForPotentialSupportedPatterns(IUIAutomationElement pElement, out nint patternIds, out nint patternNames);
    [PreserveSig] int PollForPotentialSupportedProperties(IUIAutomationElement pElement, out nint propertyIds, out nint propertyNames);
    [PreserveSig] int CheckNotSupported([MarshalAs(UnmanagedType.Struct)] object value, [MarshalAs(UnmanagedType.Bool)] out bool isNotSupported);
    [PreserveSig] int get_ReservedNotSupportedValue([MarshalAs(UnmanagedType.IUnknown)] out object notSupportedValue);
    [PreserveSig] int get_ReservedMixedAttributeValue([MarshalAs(UnmanagedType.IUnknown)] out object mixedAttributeValue);
    [PreserveSig] int ElementFromIAccessible(nint accessible, int childId, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromIAccessibleBuildCache(nint accessible, int childId, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);

    // IUIAutomation2 additions
    [PreserveSig] int get_AutoSetFocus([MarshalAs(UnmanagedType.Bool)] out bool autoSetFocus);
    [PreserveSig] int put_AutoSetFocus([MarshalAs(UnmanagedType.Bool)] bool autoSetFocus);
    [PreserveSig] int get_ConnectionTimeout(out uint timeout);
    [PreserveSig] int put_ConnectionTimeout(uint timeout);
    [PreserveSig] int get_TransactionTimeout(out uint timeout);
    [PreserveSig] int put_TransactionTimeout(uint timeout);
}

[ComImport]
[Guid("352ffba8-0973-437c-a61f-f64cafd81df9")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationCondition { }

[ComImport]
[Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationCacheRequest
{
    [PreserveSig] int AddProperty(int propertyId);
    [PreserveSig] int AddPattern(int patternId);
    [PreserveSig] int Clone(out IUIAutomationCacheRequest? clonedRequest);
    [PreserveSig] int get_TreeScope(out TreeScope scope);
    [PreserveSig] int put_TreeScope(TreeScope scope);
    [PreserveSig] int get_TreeFilter(out IUIAutomationCondition? filter);
    [PreserveSig] int put_TreeFilter(IUIAutomationCondition filter);
    [PreserveSig] int get_AutomationElementMode(out AutomationElementMode mode);
    [PreserveSig] int put_AutomationElementMode(AutomationElementMode mode);
}

[ComImport]
[Guid("4042c624-389c-4afc-a630-9df854a541fc")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTreeWalker
{
    [PreserveSig] int GetParentElement(IUIAutomationElement element, out IUIAutomationElement? parent);
    [PreserveSig] int GetFirstChildElement(IUIAutomationElement element, out IUIAutomationElement? first);
    [PreserveSig] int GetLastChildElement(IUIAutomationElement element, out IUIAutomationElement? last);
    [PreserveSig] int GetNextSiblingElement(IUIAutomationElement element, out IUIAutomationElement? next);
    [PreserveSig] int GetPreviousSiblingElement(IUIAutomationElement element, out IUIAutomationElement? previous);
    [PreserveSig] int NormalizeElement(IUIAutomationElement element, out IUIAutomationElement? normalized);
    [PreserveSig] int GetParentElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? parent);
    [PreserveSig] int GetFirstChildElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? first);
    [PreserveSig] int GetLastChildElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? last);
    [PreserveSig] int GetNextSiblingElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? next);
    [PreserveSig] int GetPreviousSiblingElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? previous);
    [PreserveSig] int NormalizeElementBuildCache(IUIAutomationElement element, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? normalized);
    [PreserveSig] int get_Condition(out IUIAutomationCondition? condition);
}

[ComImport]
[Guid("14314595-b4bc-4055-95f2-58f2e42c9855")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElementArray
{
    [PreserveSig] int get_Length(out int length);
    [PreserveSig] int GetElement(int index, out IUIAutomationElement? element);
}

[ComImport]
[Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElement
{
    [PreserveSig] int SetFocus();
    [PreserveSig] int GetRuntimeId([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] out int[]? runtimeId);
    [PreserveSig] int FindFirst(TreeScope scope, IUIAutomationCondition condition, out IUIAutomationElement? found);
    [PreserveSig] int FindAll(TreeScope scope, IUIAutomationCondition condition, out IUIAutomationElementArray? found);
    [PreserveSig] int FindFirstBuildCache(TreeScope scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? found);
    [PreserveSig] int FindAllBuildCache(TreeScope scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElementArray? found);
    [PreserveSig] int BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? updatedElement);
    [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object? retVal);
    [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, [MarshalAs(UnmanagedType.Bool)] bool ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object? retVal);
    [PreserveSig] int GetCachedPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object? retVal);
    [PreserveSig] int GetCachedPropertyValueEx(int propertyId, [MarshalAs(UnmanagedType.Bool)] bool ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object? retVal);
    [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
    [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
    [PreserveSig] int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
    [PreserveSig] int GetCachedPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
    [PreserveSig] int GetCachedParent(out IUIAutomationElement? parent);
    [PreserveSig] int GetCachedChildren(out IUIAutomationElementArray? children);
    [PreserveSig] int get_CurrentProcessId(out int retVal);
    [PreserveSig] int get_CurrentControlType(out int retVal);
    [PreserveSig] int get_CurrentLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentAcceleratorKey([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentAccessKey([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentHasKeyboardFocus([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentIsKeyboardFocusable([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentIsEnabled([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentAutomationId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentClassName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentHelpText([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentCulture(out int retVal);
    [PreserveSig] int get_CurrentIsControlElement([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentIsContentElement([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentIsPassword([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentNativeWindowHandle(out nint retVal);
    [PreserveSig] int get_CurrentItemType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentIsOffscreen([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentOrientation(out int retVal);
    [PreserveSig] int get_CurrentFrameworkId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentIsRequiredForForm([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentItemStatus([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentBoundingRectangle(out Win32Native.RECT retVal);
    [PreserveSig] int get_CurrentLabeledBy(out IUIAutomationElement? retVal);
    [PreserveSig] int get_CurrentAriaRole([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentAriaProperties([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentIsDataValidForForm([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentControllerFor(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CurrentDescribedBy(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CurrentFlowsTo(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CurrentProviderDescription([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedProcessId(out int retVal);
    [PreserveSig] int get_CachedControlType(out int retVal);
    [PreserveSig] int get_CachedLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedAcceleratorKey([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedAccessKey([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedHasKeyboardFocus([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedIsKeyboardFocusable([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedIsEnabled([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedAutomationId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedClassName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedHelpText([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedCulture(out int retVal);
    [PreserveSig] int get_CachedIsControlElement([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedIsContentElement([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedIsPassword([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedNativeWindowHandle(out nint retVal);
    [PreserveSig] int get_CachedItemType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedIsOffscreen([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedOrientation(out int retVal);
    [PreserveSig] int get_CachedFrameworkId([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedIsRequiredForForm([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedItemStatus([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedBoundingRectangle(out Win32Native.RECT retVal);
    [PreserveSig] int get_CachedLabeledBy(out IUIAutomationElement? retVal);
    [PreserveSig] int get_CachedAriaRole([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedAriaProperties([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedIsDataValidForForm([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedControllerFor(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CachedDescribedBy(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CachedFlowsTo(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CachedProviderDescription([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int GetClickablePoint(out Win32Native.POINT clickable, [MarshalAs(UnmanagedType.Bool)] out bool gotClickable);
}

[ComImport]
[Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationInvokePattern
{
    [PreserveSig] int Invoke();
}

[ComImport]
[Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationValuePattern
{
    [PreserveSig] int SetValue([MarshalAs(UnmanagedType.BStr)] string val);
    [PreserveSig] int get_CurrentValue([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentIsReadOnly([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedValue([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CachedIsReadOnly([MarshalAs(UnmanagedType.Bool)] out bool retVal);
}

[ComImport]
[Guid("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTogglePattern
{
    [PreserveSig] int Toggle();
    [PreserveSig] int get_CurrentToggleState(out ToggleState retVal);
    [PreserveSig] int get_CachedToggleState(out ToggleState retVal);
}

[ComImport]
[Guid("a8efa66a-0fda-421a-9194-38021f3578ea")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationSelectionItemPattern
{
    [PreserveSig] int Select();
    [PreserveSig] int AddToSelection();
    [PreserveSig] int RemoveFromSelection();
    [PreserveSig] int get_CurrentIsSelected([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CurrentSelectionContainer(out IUIAutomationElement? retVal);
    [PreserveSig] int get_CachedIsSelected([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    [PreserveSig] int get_CachedSelectionContainer(out IUIAutomationElement? retVal);
}

[ComImport]
[Guid("619be086-1f4e-4ee4-bafa-210128738730")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationExpandCollapsePattern
{
    [PreserveSig] int Expand();
    [PreserveSig] int Collapse();
    [PreserveSig] int get_CurrentExpandCollapseState(out ExpandCollapseState retVal);
    [PreserveSig] int get_CachedExpandCollapseState(out ExpandCollapseState retVal);
}

[ComImport]
[Guid("a543cc6a-f4ae-494b-8239-c814481187a8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextRange
{
    [PreserveSig] int Clone(out IUIAutomationTextRange? clonedRange);
    [PreserveSig] int Compare(IUIAutomationTextRange range, [MarshalAs(UnmanagedType.Bool)] out bool areSame);
    [PreserveSig] int CompareEndpoints(int srcEndPoint, IUIAutomationTextRange range, int targetEndPoint, out int compValue);
    [PreserveSig] int ExpandToEnclosingUnit(int textUnit);
    [PreserveSig] int FindAttribute(int attr, [MarshalAs(UnmanagedType.Struct)] object val, [MarshalAs(UnmanagedType.Bool)] bool backward, out IUIAutomationTextRange? found);
    [PreserveSig] int FindText([MarshalAs(UnmanagedType.BStr)] string text, [MarshalAs(UnmanagedType.Bool)] bool backward, [MarshalAs(UnmanagedType.Bool)] bool ignoreCase, out IUIAutomationTextRange? found);
    [PreserveSig] int GetAttributeValue(int attr, [MarshalAs(UnmanagedType.Struct)] out object? value);
    [PreserveSig] int GetBoundingRectangles(out nint boundingRects);
    [PreserveSig] int GetEnclosingElement(out IUIAutomationElement? enclosingElement);
    [PreserveSig] int GetText(int maxLength, [MarshalAs(UnmanagedType.BStr)] out string? text);
    [PreserveSig] int Move(int unit, int count, out int moved);
    [PreserveSig] int MoveEndpointByUnit(int endpoint, int unit, int count, out int moved);
    [PreserveSig] int MoveEndpointByRange(int srcEndPoint, IUIAutomationTextRange range, int targetEndPoint);
    [PreserveSig] int Select();
    [PreserveSig] int AddToSelection();
    [PreserveSig] int RemoveFromSelection();
    [PreserveSig] int ScrollIntoView([MarshalAs(UnmanagedType.Bool)] bool alignToTop);
    [PreserveSig] int GetChildren(out IUIAutomationElementArray? children);
}

[ComImport]
[Guid("32eba289-3583-42c9-9c59-3b6d9a1e9b6a")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextPattern
{
    [PreserveSig] int RangeFromPoint(Win32Native.POINT pt, out IUIAutomationTextRange? range);
    [PreserveSig] int RangeFromChild(IUIAutomationElement child, out IUIAutomationTextRange? range);
    [PreserveSig] int GetSelection(out nint ranges);
    [PreserveSig] int GetVisibleRanges(out nint ranges);
    [PreserveSig] int get_DocumentRange(out IUIAutomationTextRange? range);
    [PreserveSig] int get_SupportedTextSelection(out int supportedTextSelection);
}
