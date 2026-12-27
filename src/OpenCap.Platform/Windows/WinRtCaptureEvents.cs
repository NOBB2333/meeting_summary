using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OpenCap.Platform.Windows;

/// <summary>Owns the wait handles until both WinRT delegate references have been released.</summary>
internal sealed class WinRtCaptureSignal
{
    private int _references = 1;
    internal AutoResetEvent FrameArrived { get; } = new(false);
    internal ManualResetEvent Closed { get; } = new(false);

    internal void AddReference() => Interlocked.Increment(ref _references);
    internal void ReleaseReference()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        FrameArrived.Dispose();
        Closed.Dispose();
    }
}

/// <summary>NativeAOT-compatible agile WinRT TypedEventHandler; callbacks only wake the capture thread.</summary>
internal static unsafe class WinRtCaptureEvents
{
    internal static readonly Guid FrameArrivedId = new("51A947F7-79CF-5A3E-A3A5-1289CFA6DFE8");
    internal static readonly Guid ItemClosedId = new("E9C610C0-A68C-5BD9-8021-8589346EEEE2");
    private static readonly Guid UnknownId = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid AgileId = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    private static readonly nint* HandlerVtable = CreateVtable();

    [StructLayout(LayoutKind.Sequential)]
    private struct Handler
    {
        internal nint* Vtable;
        internal int References;
        internal nint State;
        internal Guid InterfaceId;
        internal int IsClosed;
    }

    internal static nint Create(WinRtCaptureSignal signal, bool closed)
    {
        ArgumentNullException.ThrowIfNull(signal);
        Handler* handler = (Handler*)NativeMemory.AllocZeroed((nuint)sizeof(Handler));
        if (handler == null) throw new OutOfMemoryException();
        GCHandle state = default;
        bool referenced = false;
        try
        {
            state = GCHandle.Alloc(signal);
            signal.AddReference();
            referenced = true;
            handler->Vtable = HandlerVtable;
            handler->References = 1;
            handler->State = GCHandle.ToIntPtr(state);
            handler->InterfaceId = closed ? ItemClosedId : FrameArrivedId;
            handler->IsClosed = closed ? 1 : 0;
            return (nint)handler;
        }
        catch
        {
            if (state.IsAllocated) state.Free();
            if (referenced) signal.ReleaseReference();
            NativeMemory.Free(handler);
            throw;
        }
    }

    internal static void Release(nint value)
    {
        if (value != 0) _ = ReleaseCore((Handler*)value);
    }

    private static nint* CreateVtable()
    {
        nint* table = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(WinRtCaptureEvents), 4 * sizeof(nint));
        table[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QueryInterface;
        table[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef;
        table[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&ReleaseCallback;
        table[3] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, int>)&Invoke;
        return table;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QueryInterface(nint value, Guid* iid, nint* result)
    {
        if (value == 0 || iid == null || result == null) return unchecked((int)0x80004003);
        *result = 0;
        Handler* handler = (Handler*)value;
        if (*iid != handler->InterfaceId && *iid != UnknownId && *iid != AgileId) return unchecked((int)0x80004002);
        _ = Interlocked.Increment(ref handler->References);
        *result = value;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint AddRef(nint value) => unchecked((uint)Interlocked.Increment(ref ((Handler*)value)->References));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ReleaseCallback(nint value) => ReleaseCore((Handler*)value);

    private static uint ReleaseCore(Handler* handler)
    {
        int remaining = Interlocked.Decrement(ref handler->References);
        if (remaining != 0) return unchecked((uint)remaining);
        try
        {
            GCHandle handle = GCHandle.FromIntPtr(handler->State);
            WinRtCaptureSignal? signal = handle.Target as WinRtCaptureSignal;
            handle.Free();
            signal?.ReleaseReference();
        }
        catch (Exception) { }
        NativeMemory.Free(handler);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Invoke(nint value, nint sender, nint args)
    {
        try
        {
            Handler* handler = (Handler*)value;
            if (GCHandle.FromIntPtr(handler->State).Target is not WinRtCaptureSignal signal) return unchecked((int)0x80004005);
            if (handler->IsClosed != 0) signal.Closed.Set();
            else signal.FrameArrived.Set();
            return 0;
        }
        catch (Exception) { return unchecked((int)0x80004005); }
    }
}
