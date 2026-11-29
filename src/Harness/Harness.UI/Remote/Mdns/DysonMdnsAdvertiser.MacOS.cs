using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DysonHarness;

namespace Harness.UI.Remote.Mdns;

// macOS DNS-SD via libsystem_dnssd (dns_sd.h), which every macOS process already has loaded.
// UNVERIFIED: written from the dns_sd.h contract; it cannot run on the Windows dev box. Compiles on every OS:
// only reachable behind OperatingSystem.IsMacOS() in DysonMdnsAdvertiser.cs.
public sealed partial class DysonMdnsAdvertiser
{
    private const string DnsSdLibrary = "/usr/lib/system/libsystem_dnssd.dylib";
    private const int KDnsServiceErrPolicyDenied = -65570;
    private const int TxtRecordRefSize = 16; // TXTRecordRef is struct { char privatedata[16]; }

    private const string LocalNetworkDeniedMessage =
        "Allow Dyson Harness in System Settings > Privacy & Security > Local Network; manual address still works";

    private IntPtr _macServiceRef;

    [DllImport(DnsSdLibrary, ExactSpelling = true)]
    private static extern int DNSServiceRegister(
        out IntPtr sdRef,
        uint flags,
        uint interfaceIndex,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string regtype,
        IntPtr domain,
        IntPtr host,
        ushort port,
        ushort txtLen,
        IntPtr txtRecord,
        IntPtr callBack,
        IntPtr context);

    [DllImport(DnsSdLibrary, ExactSpelling = true)]
    private static extern void DNSServiceRefDeallocate(IntPtr sdRef);

    [DllImport(DnsSdLibrary, ExactSpelling = true)]
    private static extern void TXTRecordCreate(IntPtr txtRecord, ushort bufferLen, IntPtr buffer);

    [DllImport(DnsSdLibrary, ExactSpelling = true)]
    private static extern int TXTRecordSetValue(
        IntPtr txtRecord,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
        byte valueSize,
        byte[] value);

    [DllImport(DnsSdLibrary, ExactSpelling = true)]
    private static extern ushort TXTRecordGetLength(IntPtr txtRecord);

    [DllImport(DnsSdLibrary, ExactSpelling = true)]
    private static extern IntPtr TXTRecordGetBytesPtr(IntPtr txtRecord);

    [DllImport(DnsSdLibrary, ExactSpelling = true)]
    private static extern void TXTRecordDeallocate(IntPtr txtRecord);

    [SupportedOSPlatform("macos")]
    private VoidResult<string> StartMacOS(string instanceName, int port, IReadOnlyDictionary<string, string> txt)
    {
        var txtRef = Marshal.AllocHGlobal(TxtRecordRefSize);
        try
        {
            for (var i = 0; i < TxtRecordRefSize; i++)
                Marshal.WriteByte(txtRef, i, 0);

            // bufferLen 0 + null buffer: the library heap-allocates and grows the record itself.
            TXTRecordCreate(txtRef, 0, IntPtr.Zero);
            try
            {
                foreach (var (key, value) in txt)
                {
                    var bytes = Encoding.UTF8.GetBytes(value);
                    if (bytes.Length > byte.MaxValue)
                        return VoidResult<string>.AsError($"mDNS: TXT value for '{key}' exceeds 255 bytes.");

                    var setRc = TXTRecordSetValue(txtRef, key, (byte)bytes.Length, bytes);
                    if (setRc != 0)
                        return VoidResult<string>.AsError($"mDNS: TXT key '{key}' rejected by dns_sd (error {setRc}).");
                }

                // Port must be in network byte order. flags 0, interfaceIndex 0 = all interfaces, null callback.
                var networkPort = (ushort)IPAddress.HostToNetworkOrder((short)port);
                var rc = DNSServiceRegister(
                    out var sdRef,
                    0,
                    0,
                    ToInstanceLabel(instanceName),
                    ServiceType,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    networkPort,
                    TXTRecordGetLength(txtRef),
                    TXTRecordGetBytesPtr(txtRef),
                    IntPtr.Zero,
                    IntPtr.Zero);

                if (rc != 0)
                {
                    return VoidResult<string>.AsError(rc == KDnsServiceErrPolicyDenied
                        ? LocalNetworkDeniedMessage
                        : $"mDNS: DNSServiceRegister failed (error {rc}).");
                }

                _macServiceRef = sdRef;
                return VoidResult<string>.Success;
            }
            finally
            {
                TXTRecordDeallocate(txtRef);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return VoidResult<string>.AsError("mDNS: macOS dns_sd library is unavailable.", ex);
        }
        finally
        {
            Marshal.FreeHGlobal(txtRef);
        }
    }

    [SupportedOSPlatform("macos")]
    private VoidResult<string> StopMacOS()
    {
        var sdRef = _macServiceRef;
        if (sdRef == IntPtr.Zero)
            return VoidResult<string>.Success;

        _macServiceRef = IntPtr.Zero;
        try
        {
            DNSServiceRefDeallocate(sdRef);
            return VoidResult<string>.Success;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return VoidResult<string>.AsError("mDNS: macOS dns_sd library is unavailable.", ex);
        }
    }
}
