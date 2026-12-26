using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using DysonHarness;

namespace Harness.UI.Remote.Mdns;

// Windows 10+ DNS-SD browse via dnsapi.dll (windns.h): DnsServiceBrowse reports PTR records (TTL 0 = gone), each new
// instance is then resolved once with DnsServiceResolve (SRV + TXT + addresses). Compiles on every OS: only reachable
// behind OperatingSystem.IsWindows() in DysonMdnsBrowser.cs. Native callbacks are static delegates that find their
// owner through a context id, so a callback that fires after Dispose finds nothing and only frees what it was handed.
// ponytail: an instance is resolved at most once per 5 s per PTR announcement (a TXT change shows up on the next
// announcement the responder sends), and a sub-5-s repeat announcement is not re-resolved.
public sealed partial class DysonMdnsBrowser
{
    private const uint DnsRequestPending = 9506;
    private const int DnsFreeRecordList = 1;
    private const ushort DnsTypePtr = 12;
    private static readonly long ResolveDebounceTicks = TimeSpan.FromSeconds(5).Ticks;

    private static long _winIds;
    private static readonly ConcurrentDictionary<long, WinSession> WinSessions = new();
    private static readonly ConcurrentDictionary<long, WinResolve> WinResolves = new();
    private static readonly WinBrowseCallback BrowseCallback = OnWinBrowse;
    private static readonly WinResolveCallback ResolveCallback = OnWinResolve;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WinBrowseCallback(uint status, IntPtr queryContext, IntPtr dnsRecord);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WinResolveCallback(uint status, IntPtr queryContext, IntPtr serviceInstance);

    // DNS_SERVICE_BROWSE_REQUEST and DNS_SERVICE_RESOLVE_REQUEST share this layout (version 1).
    [StructLayout(LayoutKind.Sequential)]
    private struct WinRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr QueryName;
        public IntPtr Callback;
        public IntPtr Context;
    }

    // DNS_SERVICE_INSTANCE (windns.h); natural packing matches the native layout on x86/x64/arm64.
    [StructLayout(LayoutKind.Sequential)]
    private struct WinServiceInstance
    {
        public IntPtr InstanceName;
        public IntPtr HostName;
        public IntPtr Ip4Address;
        public IntPtr Ip6Address;
        public ushort Port;
        public ushort Priority;
        public ushort Weight;
        public uint PropertyCount;
        public IntPtr Keys;
        public IntPtr Values;
        public uint InterfaceIndex;
    }

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceBrowse(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceBrowseCancel(IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceResolve(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceResolveCancel(IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsServiceFreeInstance(IntPtr instance);

    // DnsRecordListFree is a macro for DnsFree(list, DnsFreeRecordList).
    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsFree(IntPtr data, int freeType);

    [SupportedOSPlatform("windows")]
    private IDisposable? StartWindows(string serviceType, ChannelWriter<DysonMdnsRecord> writer)
    {
        var session = new WinSession(Interlocked.Increment(ref _winIds), serviceType, writer, m => Log(m));
        WinSessions[session.Id] = session;

        session.Name = Marshal.StringToHGlobalUni($"{serviceType}.local");
        session.Cancel = Marshal.AllocHGlobal(IntPtr.Size);
        Marshal.WriteIntPtr(session.Cancel, IntPtr.Zero);
        session.Request = Marshal.AllocHGlobal(Marshal.SizeOf<WinRequest>());
        Marshal.StructureToPtr(
            new WinRequest
            {
                Version = 1,
                InterfaceIndex = 0,
                QueryName = session.Name,
                Callback = Marshal.GetFunctionPointerForDelegate(BrowseCallback),
                Context = (IntPtr)session.Id,
            },
            session.Request,
            fDeleteOld: false);

        var rc = DnsServiceBrowse(session.Request, session.Cancel);
        if (rc != DnsRequestPending && rc != 0)
        {
            session.Dispose();
            Log($"mDNS browse: DnsServiceBrowse failed (Win32 error {rc}).");
            return null;
        }

        session.Started = true;
        return session;
    }

    private static void OnWinBrowse(uint status, IntPtr context, IntPtr records)
    {
        try
        {
            if (status == 0 && WinSessions.TryGetValue((long)context, out var session) && !session.Disposed)
                session.HandleBrowse(records);
        }
        catch
        {
            // Never let an exception cross the native boundary.
        }
        finally
        {
            if (records != IntPtr.Zero)
                DnsFree(records, DnsFreeRecordList);
        }
    }

    private static void OnWinResolve(uint status, IntPtr context, IntPtr instance)
    {
        try
        {
            if (WinResolves.TryRemove((long)context, out var resolve))
            {
                if (status == 0 && instance != IntPtr.Zero && !resolve.Session.Disposed)
                    resolve.Session.EmitResolved(instance);
                resolve.Free();
            }
        }
        catch
        {
            // Never let an exception cross the native boundary.
        }
        finally
        {
            if (instance != IntPtr.Zero)
                DnsServiceFreeInstance(instance);
        }
    }

    private sealed class WinResolve(WinSession session)
    {
        public WinSession Session { get; } = session;
        public IntPtr Name;
        public IntPtr Request;
        public IntPtr Cancel;

        public void Free()
        {
            if (Request != IntPtr.Zero)
                Marshal.FreeHGlobal(Request);
            if (Name != IntPtr.Zero)
                Marshal.FreeHGlobal(Name);
            if (Cancel != IntPtr.Zero)
                Marshal.FreeHGlobal(Cancel);
            Request = Name = Cancel = IntPtr.Zero;
        }
    }

    private sealed class WinSession(long id, string serviceType, ChannelWriter<DysonMdnsRecord> writer, Action<string> log)
        : IDisposable
    {
        private readonly string _suffix = $".{serviceType}.local";
        private readonly ConcurrentDictionary<string, long> _lastResolve = new(StringComparer.OrdinalIgnoreCase);
        private long _resolveIds;

        public long Id { get; } = id;
        public volatile bool Disposed;
        public bool Started; // DnsServiceBrowse accepted: only then is there something to cancel
        public IntPtr Name;
        public IntPtr Cancel;
        public IntPtr Request;

        // Walks the PTR list of one browse callback. Name layout: pNext, pName, wType, wDataLength, Flags, dwTtl, dwReserved, Data.
        public void HandleBrowse(IntPtr records)
        {
            var typeOffset = 2 * IntPtr.Size;
            var ttlOffset = typeOffset + 8;
            var dataOffset = typeOffset + 16;
            for (var p = records; p != IntPtr.Zero; p = Marshal.ReadIntPtr(p))
            {
                if ((ushort)Marshal.ReadInt16(p, typeOffset) != DnsTypePtr)
                    continue;
                var full = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, dataOffset))?.TrimEnd('.');
                var label = InstanceLabel(full);
                if (full is null || label is null)
                    continue;

                if ((uint)Marshal.ReadInt32(p, ttlOffset) == 0)
                {
                    _lastResolve.TryRemove(label, out _);
                    writer.TryWrite(new DysonMdnsRecord(label, null, 0, [], new Dictionary<string, string>(), Lost: true));
                    continue;
                }

                var now = DateTime.UtcNow.Ticks;
                if (_lastResolve.TryGetValue(label, out var last) && now - last < ResolveDebounceTicks)
                    continue;
                _lastResolve[label] = now;
                StartResolve(full);
            }
        }

        public void EmitResolved(IntPtr instancePtr)
        {
            var inst = Marshal.PtrToStructure<WinServiceInstance>(instancePtr);
            var label = InstanceLabel(Marshal.PtrToStringUni(inst.InstanceName)?.TrimEnd('.'));
            if (label is null)
                return;

            var addresses = new List<IPAddress>();
            if (inst.Ip4Address != IntPtr.Zero)
            {
                var b = new byte[4]; // IP4_ADDRESS holds the bytes in network order
                Marshal.Copy(inst.Ip4Address, b, 0, 4);
                addresses.Add(new IPAddress(b));
            }

            if (inst.Ip6Address != IntPtr.Zero)
            {
                var b = new byte[16];
                Marshal.Copy(inst.Ip6Address, b, 0, 16);
                addresses.Add(new IPAddress(b));
            }

            var txt = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < inst.PropertyCount && inst.Keys != IntPtr.Zero; i++)
            {
                var key = Marshal.PtrToStringUni(Marshal.ReadIntPtr(inst.Keys, i * IntPtr.Size));
                if (string.IsNullOrEmpty(key))
                    continue;
                var valuePtr = inst.Values == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(inst.Values, i * IntPtr.Size);
                txt[key] = valuePtr == IntPtr.Zero ? "" : Marshal.PtrToStringUni(valuePtr) ?? "";
            }

            writer.TryWrite(new DysonMdnsRecord(label, Marshal.PtrToStringUni(inst.HostName), inst.Port, addresses, txt));
        }

        public void Dispose()
        {
            if (Disposed)
                return;
            Disposed = true;
            WinSessions.TryRemove(Id, out _);

            try
            {
                if (Started)
                    DnsServiceBrowseCancel(Cancel);
                foreach (var (resolveId, resolve) in WinResolves.ToArray())
                {
                    if (resolve.Session != this || !WinResolves.TryRemove(resolveId, out _))
                        continue;
                    DnsServiceResolveCancel(resolve.Cancel);
                    resolve.Free();
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                log("mDNS browse: cancel failed: " + ex.Message);
            }

            if (Request != IntPtr.Zero)
                Marshal.FreeHGlobal(Request);
            if (Name != IntPtr.Zero)
                Marshal.FreeHGlobal(Name);
            if (Cancel != IntPtr.Zero)
                Marshal.FreeHGlobal(Cancel);
            Request = Name = Cancel = IntPtr.Zero;
            writer.TryComplete();
        }

        private void StartResolve(string fullName)
        {
            var resolveId = Interlocked.Increment(ref _resolveIds) * 1_000_000 + Id; // unique across sessions
            var resolve = new WinResolve(this)
            {
                Name = Marshal.StringToHGlobalUni(fullName),
                Cancel = Marshal.AllocHGlobal(IntPtr.Size),
                Request = Marshal.AllocHGlobal(Marshal.SizeOf<WinRequest>()),
            };
            Marshal.WriteIntPtr(resolve.Cancel, IntPtr.Zero);
            Marshal.StructureToPtr(
                new WinRequest
                {
                    Version = 1,
                    InterfaceIndex = 0,
                    QueryName = resolve.Name,
                    Callback = Marshal.GetFunctionPointerForDelegate(ResolveCallback),
                    Context = (IntPtr)resolveId,
                },
                resolve.Request,
                fDeleteOld: false);

            WinResolves[resolveId] = resolve;
            var rc = DnsServiceResolve(resolve.Request, resolve.Cancel);
            if (rc != DnsRequestPending && rc != 0 && WinResolves.TryRemove(resolveId, out _))
            {
                resolve.Free();
                log($"mDNS browse: DnsServiceResolve failed (Win32 error {rc}).");
            }
        }

        // "Office PC._dysonharness._tcp.local" -> "Office PC"; null when it is not an instance of this service type.
        private string? InstanceLabel(string? fullName) =>
            fullName is not null && fullName.Length > _suffix.Length && fullName.EndsWith(_suffix, StringComparison.OrdinalIgnoreCase)
                ? fullName[..^_suffix.Length]
                : null;
    }
}
