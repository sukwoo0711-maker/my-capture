using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Capture;

/// <summary>
/// Late-bound calls on the object model of an Office window that already exists. Every object handed out is
/// released when this one is disposed, so Office can close normally. For one background STA thread.
/// </summary>
internal sealed class OfficeObjects(CancellationToken cancellation) : IDisposable
{
    private const uint NativeObjectModel = 0xFFFFFFF0;
    private readonly List<object> _objects = [];

    /// <summary>
    /// The object model behind the first visible child of <paramref name="window"/> with the class name, for
    /// example Excel's Window behind <c>EXCEL7</c>; null when there is none.
    /// </summary>
    internal object? OfContentWindow(IntPtr window, string className)
    {
        IntPtr content = IntPtr.Zero;
        NativeMethods.EnumWindowsProc visitor = (child, _) =>
        {
            if (cancellation.IsCancellationRequested) return false;
            if (!HasClass(child, className) || !NativeMethods.IsWindowVisible(child)) return true;
            content = child;
            return false;
        };
        _ = EnumChildWindows(window, visitor, IntPtr.Zero);
        cancellation.ThrowIfCancellationRequested();
        Guid dispatchId = new("00020400-0000-0000-C000-000000000046");
        return content != IntPtr.Zero && AccessibleObjectFromWindow(content, NativeObjectModel, ref dispatchId, out object native) >= 0
            ? Own(native) : null;
    }

    /// <summary>Reads a property; Excel's take arguments, so it is asked for as Visual Basic does.</summary>
    internal object Get(object target, string name, params object[] arguments) =>
        Own(Invoke(target, name, BindingFlags.GetProperty | BindingFlags.InvokeMethod, arguments) ?? throw new InvalidOperationException());

    internal void Set(object target, string name, object value) => Invoke(target, name, BindingFlags.SetProperty, [value]);

    internal void Call(object target, string name)
    {
        if (Invoke(target, name, BindingFlags.InvokeMethod, []) is { } result) Own(result);
    }

    public void Dispose()
    {
        for (int index = _objects.Count - 1; index >= 0; index--) Marshal.ReleaseComObject(_objects[index]);
        _objects.Clear();
    }

    /// <summary>Office turned the call away because it is calculating, editing a cell or showing a dialog.</summary>
    internal static bool IsBusy(Exception error)
    {
        Exception cause = error is TargetInvocationException { InnerException: { } inner } ? inner : error;
        // RPC_E_CALL_REJECTED, RPC_E_SERVERCALL_RETRYLATER and Excel's own answer while a cell is edited.
        return cause is COMException com && (uint)com.HResult is 0x80010001 or 0x8001010A or 0x800AC472;
    }

    internal static bool HasClass(IntPtr window, string className)
    {
        var name = new StringBuilder(NativeMethods.MaxClassNameLength + 1);
        return NativeMethods.GetClassName(window, name, name.Capacity) > 0 && name.ToString() == className;
    }

    private object? Invoke(object target, string name, BindingFlags kind, object[] arguments)
    {
        cancellation.ThrowIfCancellationRequested();
        return target.GetType().InvokeMember(name, kind, null, target, arguments);
    }

    private object Own(object value)
    {
        if (Marshal.IsComObject(value)) _objects.Add(value);
        return value;
    }

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(IntPtr window, uint objectId, ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out object result);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, NativeMethods.EnumWindowsProc callback, IntPtr parameter);
}
