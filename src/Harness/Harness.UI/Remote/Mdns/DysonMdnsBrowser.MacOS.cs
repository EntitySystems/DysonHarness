using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using DysonHarness;

namespace Harness.UI.Remote.Mdns;

// macOS DNS-SD browse via libsystem_dnssd (dns_sd.h). One shared connection (DNSServiceCreateConnection) carries the
// browse plus one resolve and one IPv4 getaddrinfo sub-ref per instance; a single worker thread polls the connection fd
// and runs DNSServiceProcessResult, so every callback runs on that thread. Sub-refs are deallocated on that thread after
// ProcessResult returns, never inside a callback.
// UNVERIFIED: written from the dns_sd.h contract; it cannot run on the Windows dev box. Compiles on every OS: only
// reachable behind OperatingSystem.IsMacOS() in DysonMdnsBrowser.cs.
// ponytail: IPv4 addresses only (the discovery prefers IPv4 and falls back to the host name; an IPv6-only peer is not
// reported until manual entry).
public sealed partial class DysonMdnsBrowser
{
    private const string MacDnsSdLibrary = "/usr/lib/system/libsystem_dnssd.dylib";
    private const string MacLibC = "/usr/lib/libSystem.dylib";
    private const uint KDnsServiceFlagsAdd = 0x2;
    private const uint KDnsServiceFlagsShareConnection = 0x4000;
    private const uint KDnsServiceProtocolIPv4 = 0x1;
    private const int KDnsServiceErrPolicyDenied = -65570;
    private const short PollIn = 1;

    private static long _macIds;
    private static readonly ConcurrentDictionary<long, MacSession> MacSessions = new();
    private static readonly ConcurrentDictionary<long, MacInstance> MacInstances = new();
    private static readonly MacBrowseCallback MacBrowseCb = OnMacBrowse;
    private static readonly MacResolveCallback MacResolveCb = OnMacResolve;
    private static readonly MacAddrInfoCallback MacAddrInfoCb = OnMacAddrInfo;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MacBrowseCallback(
        IntPtr sdRef, uint flags, uint interfaceIndex, int errorCode,
        IntPtr serviceName, IntPtr regType, IntPtr replyDomain, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MacResolveCallback(
        IntPtr sdRef, uint flags, uint interfaceIndex, int errorCode,
        IntPtr fullName, IntPtr hostTarget, ushort port, ushort txtLen, IntPtr txtRecord, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MacAddrInfoCallback(
        IntPtr sdRef, uint flags, uint interfaceIndex, int errorCode,
        IntPtr hostName, IntPtr address, uint ttl, IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct MacPollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport(MacDnsSdLibrary, ExactSpelling = true)]
    private static extern int DNSServiceCreateConnection(out IntPtr sdRef);

    [DllImport(MacDnsSdLibrary, ExactSpelling = true)]
    private static extern int DNSServiceRefSockFD(IntPtr sdRef);

    [DllImport(MacDnsSdLibrary, ExactSpelling = true)]
    private static extern int DNSServiceProcessResult(IntPtr sdRef);

    [DllImport(MacDnsSdLibrary, ExactSpelling = true)]
    private static extern void DNSServiceRefDeallocate(IntPtr sdRef);

    [DllImport(MacDnsSdLibrary, ExactSpelling = true)]
    private static extern int DNSServiceBrowse(
        ref IntPtr sdRef,
        uint flags,
        uint interfaceIndex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string regType,
        IntPtr domain,
        IntPtr callBack,
        IntPtr context);

    [DllImport(MacDnsSdLibrary, ExactSpelling = true)]
    private static extern int DNSServiceResolve(
        ref IntPtr sdRef,
        uint flags,
        uint interfaceIndex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string regType,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string domain,
        IntPtr callBack,
        IntPtr context);

    [DllImport(MacDnsSdLibrary, ExactSpelling = true)]
    private static extern int DNSServiceGetAddrInfo(
        ref IntPtr sdRef,
        uint flags,
        uint interfaceIndex,
        uint protocol,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string hostName,
        IntPtr callBack,
        IntPtr context);

    [DllImport(MacLibC, EntryPoint = "poll")]
    private static extern int MacPoll(ref MacPollFd fds, uint nfds, int timeoutMs);

    [SupportedOSPlatform("macos")]
    private IDisposable? StartMacOS(string serviceType, ChannelWriter<DysonMdnsRecord> writer)
    {
        var rc = DNSServiceCreateConnection(out var main);
        if (rc != 0)
        {
            Log(rc == KDnsServiceErrPolicyDenied
                ? "mDNS browse: allow Dyson Harness in System Settings > Privacy & Security > Local Network; manual address still works"
                : $"mDNS browse: DNSServiceCreateConnection failed (error {rc}).");
            return null;
        }

        var session = new MacSession(Interlocked.Increment(ref _macIds), main, writer, m => Log(m));
        MacSessions[session.Id] = session;

        var browseRef = main;
        rc = DNSServiceBrowse(
            ref browseRef, KDnsServiceFlagsShareConnection, 0, serviceType, IntPtr.Zero,
            Marshal.GetFunctionPointerForDelegate(MacBrowseCb), (IntPtr)session.Id);
        if (rc != 0)
        {
            Log($"mDNS browse: DNSServiceBrowse failed (error {rc}).");
            MacSessions.TryRemove(session.Id, out _);
            DNSServiceRefDeallocate(main);
            return null;
        }

        session.BrowseRef = browseRef;
        session.Start();
        return session;
    }

    private static void OnMacBrowse(
        IntPtr sdRef, uint flags, uint interfaceIndex, int errorCode,
        IntPtr serviceName, IntPtr regType, IntPtr replyDomain, IntPtr context)
    {
        try
        {
            if (!MacSessions.TryGetValue((long)context, out var session))
                return;
            if (errorCode != 0)
            {
                session.Log(errorCode == KDnsServiceErrPolicyDenied
                    ? "mDNS browse: allow Dyson Harness in System Settings > Privacy & Security > Local Network; manual address still works"
                    : $"mDNS browse: browse error {errorCode}.");
                return;
            }

            var name = Marshal.PtrToStringUTF8(serviceName);
            if (name is null)
                return;
            if ((flags & KDnsServiceFlagsAdd) != 0)
                session.AddInstance(name, Marshal.PtrToStringUTF8(regType) ?? "", Marshal.PtrToStringUTF8(replyDomain) ?? "local.", interfaceIndex);
            else
                session.RemoveInstance(name, interfaceIndex);
        }
        catch
        {
            // Never let an exception cross the native boundary.
        }
    }

    private static void OnMacResolve(
        IntPtr sdRef, uint flags, uint interfaceIndex, int errorCode,
        IntPtr fullName, IntPtr hostTarget, ushort port, ushort txtLen, IntPtr txtRecord, IntPtr context)
    {
        try
        {
            if (errorCode != 0 || !MacInstances.TryGetValue((long)context, out var inst))
                return;
            var txt = new Dictionary<string, string>(StringComparer.Ordinal);
            var bytes = new byte[txtLen];
            if (txtLen > 0)
                Marshal.Copy(txtRecord, bytes, 0, txtLen);
            for (var i = 0; i < bytes.Length;)
            {
                var len = bytes[i++];
                if (len == 0 || i + len > bytes.Length)
                    break;
                var entry = Encoding.UTF8.GetString(bytes, i, len);
                i += len;
                var eq = entry.IndexOf('=');
                var key = eq < 0 ? entry : entry[..eq];
                if (key.Length > 0)
                    txt[key] = eq < 0 ? "" : entry[(eq + 1)..];
            }

            inst.Txt = txt;
            inst.Port = (ushort)IPAddress.NetworkToHostOrder((short)port); // network byte order on the wire
            var host = Marshal.PtrToStringUTF8(hostTarget);
            if (host is not null && !string.Equals(host, inst.HostName, StringComparison.OrdinalIgnoreCase))
            {
                inst.Session.StopAddrInfo(inst);
                inst.HostName = host;
                inst.Addresses.Clear();
                inst.Session.StartAddrInfo(inst);
            }
            else
                inst.Session.Emit(inst);
        }
        catch
        {
            // Never let an exception cross the native boundary.
        }
    }

    private static void OnMacAddrInfo(
        IntPtr sdRef, uint flags, uint interfaceIndex, int errorCode,
        IntPtr hostName, IntPtr address, uint ttl, IntPtr context)
    {
        try
        {
            if (errorCode != 0 || address == IntPtr.Zero || !MacInstances.TryGetValue((long)context, out var inst))
                return;
            // BSD sockaddr: [len][family] ... sockaddr_in: port(2) then addr(4) from offset 4.
            if (Marshal.ReadByte(address, 1) != 2) // AF_INET
                return;
            var b = new byte[4];
            Marshal.Copy(address + 4, b, 0, 4);
            var ip = new IPAddress(b);
            if ((flags & KDnsServiceFlagsAdd) != 0)
            {
                if (!inst.Addresses.Contains(ip))
                    inst.Addresses.Add(ip);
            }
            else
                inst.Addresses.Remove(ip);

            inst.Session.Emit(inst);
        }
        catch
        {
            // Never let an exception cross the native boundary.
        }
    }

    private sealed class MacInstance(long id, MacSession session, string name, uint interfaceIndex)
    {
        public long Id { get; } = id;
        public MacSession Session { get; } = session;
        public string Name { get; } = name;
        public uint InterfaceIndex { get; } = interfaceIndex;
        public IntPtr ResolveRef;
        public IntPtr AddrInfoRef;
        public string? HostName;
        public int Port;
        public IReadOnlyDictionary<string, string> Txt = new Dictionary<string, string>();
        public List<IPAddress> Addresses { get; } = [];
    }

    private sealed class MacSession(long id, IntPtr main, ChannelWriter<DysonMdnsRecord> writer, Action<string> log) : IDisposable
    {
        private readonly Dictionary<(string Name, uint If), MacInstance> _instances = [];
        private readonly List<IntPtr> _pendingDealloc = [];
        private Thread? _thread;
        private volatile bool _stop;

        public long Id { get; } = id;
        public IntPtr BrowseRef;

        public void Log(string message) => log(message);

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "dyson-mdns-browse" };
            _thread.Start();
        }

        // All of the following run on the worker thread (callbacks), so _instances needs no lock.
        public void AddInstance(string name, string regType, string domain, uint interfaceIndex)
        {
            if (_instances.ContainsKey((name, interfaceIndex)))
                return;
            var inst = new MacInstance(Interlocked.Increment(ref _macIds), this, name, interfaceIndex);
            _instances[(name, interfaceIndex)] = inst;
            MacInstances[inst.Id] = inst;

            var rref = main;
            var rc = DNSServiceResolve(
                ref rref, KDnsServiceFlagsShareConnection, interfaceIndex, name, regType, domain,
                Marshal.GetFunctionPointerForDelegate(MacResolveCb), (IntPtr)inst.Id);
            if (rc != 0)
            {
                log($"mDNS browse: DNSServiceResolve failed (error {rc}).");
                _instances.Remove((name, interfaceIndex));
                MacInstances.TryRemove(inst.Id, out _);
                return;
            }

            inst.ResolveRef = rref;
        }

        public void RemoveInstance(string name, uint interfaceIndex)
        {
            if (!_instances.Remove((name, interfaceIndex), out var inst))
                return;
            MacInstances.TryRemove(inst.Id, out _);
            Defer(inst.ResolveRef);
            Defer(inst.AddrInfoRef);
            // Lost only when no other interface still offers the instance.
            if (!_instances.Keys.Any(k => string.Equals(k.Name, name, StringComparison.Ordinal)))
                writer.TryWrite(new DysonMdnsRecord(name, null, 0, [], new Dictionary<string, string>(), Lost: true));
        }

        public void StartAddrInfo(MacInstance inst)
        {
            if (inst.HostName is null)
                return;
            var aref = main;
            var rc = DNSServiceGetAddrInfo(
                ref aref, KDnsServiceFlagsShareConnection, inst.InterfaceIndex, KDnsServiceProtocolIPv4, inst.HostName,
                Marshal.GetFunctionPointerForDelegate(MacAddrInfoCb), (IntPtr)inst.Id);
            if (rc != 0)
            {
                log($"mDNS browse: DNSServiceGetAddrInfo failed (error {rc}).");
                return;
            }

            inst.AddrInfoRef = aref;
        }

        public void StopAddrInfo(MacInstance inst)
        {
            Defer(inst.AddrInfoRef);
            inst.AddrInfoRef = IntPtr.Zero;
        }

        public void Emit(MacInstance inst) =>
            writer.TryWrite(new DysonMdnsRecord(inst.Name, inst.HostName, inst.Port, inst.Addresses.ToArray(), inst.Txt));

        public void Dispose()
        {
            _stop = true;
            // The worker releases every native ref and completes the channel on its way out; wait briefly for it.
            if (_thread is { } t && t != Thread.CurrentThread && !t.Join(TimeSpan.FromSeconds(2)))
                log("mDNS browse: worker did not stop within 2 seconds.");
        }

        private void Defer(IntPtr sdRef)
        {
            if (sdRef != IntPtr.Zero)
                _pendingDealloc.Add(sdRef);
        }

        private void Run()
        {
            try
            {
                var pfd = new MacPollFd { Fd = DNSServiceRefSockFD(main), Events = PollIn };
                while (!_stop)
                {
                    pfd.Revents = 0;
                    var n = MacPoll(ref pfd, 1, 250);
                    if (n > 0 && (pfd.Revents & PollIn) != 0)
                    {
                        var rc = DNSServiceProcessResult(main);
                        if (rc != 0)
                        {
                            log($"mDNS browse: DNSServiceProcessResult failed (error {rc}).");
                            break;
                        }
                    }

                    foreach (var sdRef in _pendingDealloc)
                        DNSServiceRefDeallocate(sdRef);
                    _pendingDealloc.Clear();
                }
            }
            catch (Exception ex)
            {
                log("mDNS browse worker failed: " + ex.Message);
            }
            finally
            {
                MacSessions.TryRemove(Id, out _);
                foreach (var inst in _instances.Values)
                {
                    MacInstances.TryRemove(inst.Id, out _);
                    Defer(inst.ResolveRef);
                    Defer(inst.AddrInfoRef);
                }

                _instances.Clear();
                Defer(BrowseRef);
                try
                {
                    foreach (var sdRef in _pendingDealloc)
                        DNSServiceRefDeallocate(sdRef);
                    _pendingDealloc.Clear();
                    DNSServiceRefDeallocate(main);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    log("mDNS browse: dns_sd unavailable while releasing: " + ex.Message);
                }

                writer.TryComplete();
            }
        }
    }
}
