using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DysonHarness;

namespace Harness.UI.Remote.Mdns;

// Windows 10+ DNS-SD via dnsapi.dll (windns.h). Registration goes through the OS mDNS responder, so there is
// no UDP 5353 contention with the Windows DNS client. Compiles on every OS: only reachable behind
// OperatingSystem.IsWindows() in DysonMdnsAdvertiser.cs. UNVERIFIED on real hardware beyond code review;
// DnsServiceConstructInstance builds DNS_SERVICE_INSTANCE for us, so no managed copy of that struct exists.
public sealed partial class DysonMdnsAdvertiser
{
    private const uint DnsRequestPending = 9506;
    private static readonly TimeSpan WindowsRegisterTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WindowsDeregisterTimeout = TimeSpan.FromSeconds(2);

    // ponytail: registrations whose deregistration did not complete in time are leaked on purpose (the OS may
    // still call the delegate / read the request); ceiling is one small allocation per stuck stop.
    private static readonly List<object> LeakedWindowsRegistrations = [];

    private WindowsRegistration? _windows;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void DnsServiceRegisterComplete(uint status, IntPtr queryContext, IntPtr serviceInstance);

    // DNS_SERVICE_REGISTER_REQUEST (windns.h). Sequential + blittable; native layout matches on x86/x64/arm64.
    [StructLayout(LayoutKind.Sequential)]
    private struct DnsServiceRegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr ServiceInstance;
        public IntPtr RegisterCompletionCallback;
        public IntPtr QueryContext;
        public IntPtr Credentials;
        public int UnicastEnabled; // BOOL
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr DnsServiceConstructInstance(
        string serviceName,
        string hostName,
        IntPtr ip4Address,
        IntPtr ip6Address,
        ushort port,
        ushort priority,
        ushort weight,
        uint propertyCount,
        IntPtr keys,
        IntPtr values);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsServiceFreeInstance(IntPtr instance);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceRegister(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceDeRegister(IntPtr request, IntPtr cancel);

    private sealed class WindowsRegistration
    {
        public DnsServiceRegisterComplete? Callback; // kept rooted until deregistration completes
        public IntPtr Instance;
        public IntPtr Request;
        public IntPtr KeysArray;
        public IntPtr ValuesArray;
        public List<IntPtr> Strings { get; } = [];
        public volatile bool Deregistering;

        public TaskCompletionSource<uint> Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<uint> Deregistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void FreeNative()
        {
            if (Instance != IntPtr.Zero)
                DnsServiceFreeInstance(Instance);
            if (Request != IntPtr.Zero)
                Marshal.FreeHGlobal(Request);
            if (KeysArray != IntPtr.Zero)
                Marshal.FreeHGlobal(KeysArray);
            if (ValuesArray != IntPtr.Zero)
                Marshal.FreeHGlobal(ValuesArray);
            foreach (var s in Strings)
                Marshal.FreeHGlobal(s);
            Instance = Request = KeysArray = ValuesArray = IntPtr.Zero;
            Strings.Clear();
        }
    }

    [SupportedOSPlatform("windows")]
    private VoidResult<string> StartWindows(string instanceName, int port, IReadOnlyDictionary<string, string> txt)
    {
        var reg = new WindowsRegistration();
        DnsServiceRegisterComplete callback = (status, _, _) =>
        {
            if (reg.Deregistering)
                reg.Deregistered.TrySetResult(status);
            else
                reg.Registered.TrySetResult(status);
        };
        reg.Callback = callback;

        try
        {
            var serviceName = $"{ToInstanceLabel(instanceName)}.{ServiceType}.local";
            var hostName = $"{Environment.MachineName}.local";

            var count = txt.Count;
            if (count > 0)
            {
                reg.KeysArray = Marshal.AllocHGlobal(count * IntPtr.Size);
                reg.ValuesArray = Marshal.AllocHGlobal(count * IntPtr.Size);
                var i = 0;
                foreach (var (key, value) in txt)
                {
                    var k = Marshal.StringToHGlobalUni(key);
                    var v = Marshal.StringToHGlobalUni(value);
                    reg.Strings.Add(k);
                    reg.Strings.Add(v);
                    Marshal.WriteIntPtr(reg.KeysArray, i * IntPtr.Size, k);
                    Marshal.WriteIntPtr(reg.ValuesArray, i * IntPtr.Size, v);
                    i++;
                }
            }

            reg.Instance = DnsServiceConstructInstance(
                serviceName,
                hostName,
                IntPtr.Zero,
                IntPtr.Zero,
                (ushort)port,
                0,
                0,
                (uint)count,
                reg.KeysArray,
                reg.ValuesArray);
            if (reg.Instance == IntPtr.Zero)
            {
                reg.FreeNative();
                return VoidResult<string>.AsError("mDNS: DnsServiceConstructInstance failed (invalid instance name or TXT).");
            }

            var request = new DnsServiceRegisterRequest
            {
                Version = 1,
                InterfaceIndex = 0,
                ServiceInstance = reg.Instance,
                RegisterCompletionCallback = Marshal.GetFunctionPointerForDelegate(callback),
                QueryContext = IntPtr.Zero,
                Credentials = IntPtr.Zero,
                UnicastEnabled = 0, // FALSE = multicast DNS
            };
            reg.Request = Marshal.AllocHGlobal(Marshal.SizeOf<DnsServiceRegisterRequest>());
            Marshal.StructureToPtr(request, reg.Request, fDeleteOld: false);

            var rc = DnsServiceRegister(reg.Request, IntPtr.Zero);
            if (rc != DnsRequestPending && rc != 0)
            {
                reg.FreeNative();
                return VoidResult<string>.AsError($"mDNS: DnsServiceRegister failed (Win32 error {rc}).");
            }

            if (rc == DnsRequestPending)
            {
                if (!reg.Registered.Task.Wait(WindowsRegisterTimeout))
                {
                    _windows = reg;
                    StopWindows();
                    return VoidResult<string>.AsError("mDNS: registration did not complete within 3 seconds.");
                }

                var status = reg.Registered.Task.Result;
                if (status != 0)
                {
                    // Registration failed, so there is nothing to deregister; the callback already fired.
                    reg.FreeNative();
                    return VoidResult<string>.AsError($"mDNS: registration failed (Win32 error {status}).");
                }
            }

            _windows = reg;
            return VoidResult<string>.Success;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            reg.FreeNative();
            return VoidResult<string>.AsError("mDNS: Windows DNS-SD API (dnsapi.dll) is unavailable on this system.", ex);
        }
    }

    [SupportedOSPlatform("windows")]
    private VoidResult<string> StopWindows()
    {
        var reg = _windows;
        if (reg is null)
            return VoidResult<string>.Success;

        _windows = null;
        try
        {
            reg.Deregistering = true;
            var rc = DnsServiceDeRegister(reg.Request, IntPtr.Zero);
            if (rc == DnsRequestPending)
            {
                if (!reg.Deregistered.Task.Wait(WindowsDeregisterTimeout))
                {
                    lock (LeakedWindowsRegistrations)
                        LeakedWindowsRegistrations.Add(reg);
                    return VoidResult<string>.AsError("mDNS: deregistration did not complete within 2 seconds.");
                }
            }
            else if (rc != 0)
            {
                reg.FreeNative();
                return VoidResult<string>.AsError($"mDNS: DnsServiceDeRegister failed (Win32 error {rc}).");
            }

            reg.FreeNative();
            return VoidResult<string>.Success;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            lock (LeakedWindowsRegistrations)
                LeakedWindowsRegistrations.Add(reg);
            return VoidResult<string>.AsError("mDNS: Windows DNS-SD API (dnsapi.dll) is unavailable on this system.", ex);
        }
    }
}
