using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Пассивный захват UDP-трафика через WinDivert. Нужен, чтобы узнать реальные
/// серверы игры (ip:port), когда TCP-соединений нет: EOS и P2P работают по UDP.
/// Пакеты не изменяются, только читаются.
/// </summary>
public class UdpTrafficCapture : IDisposable
{
    private const int LayerNetwork = 0;
    private const int AddressSize = 64;

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr WinDivertOpen(string filter, int layer, short priority, ulong flags);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    private static extern bool WinDivertRecv(IntPtr handle, byte[] packet, uint packetLen, out uint recvLen, IntPtr addr);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    private static extern bool WinDivertClose(IntPtr handle);

    public class Endpoint
    {
        public string Address { get; init; } = string.Empty;
        public int Port { get; init; }
        public int Sent { get; set; }
        public int Received { get; set; }
        public override string ToString() => $"{Address}:{Port}";
    }

    /// <summary>
    /// Слушает UDP заданное время. Если ports не пусты, учитываются только пакеты,
    /// где локальный или удалённый порт входит в список (это порты игры).
    /// </summary>
    public async Task<List<Endpoint>> CaptureAsync(IReadOnlyCollection<int> ports, int seconds, Action<string>? log = null)
    {
        var found = new Dictionary<string, Endpoint>(StringComparer.OrdinalIgnoreCase);
        IntPtr handle = IntPtr.Zero;

        try
        {
            handle = WinDivertOpen("udp", LayerNetwork, 0, 0);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                log?.Invoke($"WinDivert не открылся (код {Marshal.GetLastWin32Error()})");
                return new List<Endpoint>();
            }

            var buffer = new byte[65535];
            var addr = Marshal.AllocHGlobal(AddressSize);
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            var portSet = new HashSet<int>(ports);

            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    if (!WinDivertRecv(handle, buffer, (uint)buffer.Length, out var recvLen, addr))
                    {
                        await Task.Delay(20);
                        continue;
                    }
                    if (recvLen < 20) continue;

                    var flags = Marshal.ReadInt32(addr, 8);
                    var outbound = ((flags >> 17) & 1) == 1;
                    var ipv6 = ((flags >> 20) & 1) == 1;

                    if (!TryParseUdp(buffer, (int)recvLen, ipv6, out var srcAddr, out var srcPort, out var dstAddr, out var dstPort))
                        continue;

                    // Локальный порт: у исходящих это источник, у входящих — назначение.
                    // Именно так отсекается весь чужой UDP: mDNS, SSDP, другие приложения.
                    int localPort = outbound ? srcPort : dstPort;
                    int remotePort = outbound ? dstPort : srcPort;
                    if (localPort == 0 || remotePort == 0) continue;
                    if (portSet.Count > 0 && !portSet.Contains(localPort)) continue;

                    if (Environment.GetEnvironmentVariable("NOKRON_UDP_DEBUG") == "1")
                        log?.Invoke($"пакет {(ipv6 ? "v6" : "v4")} {srcAddr}:{srcPort} -> {dstAddr}:{dstPort} " +
                                    $"{(outbound ? "out" : "in")} local={localPort}");

                    var remoteIp = outbound ? dstAddr : srcAddr;
                    if (remoteIp == null) continue;
                    if (remoteIp.StartsWith("224.") || remoteIp.StartsWith("239.")) continue; // multicast
                    if (IPAddress.IsLoopback(IPAddress.Parse(remoteIp))) continue;

                    var key = remoteIp + ":" + remotePort;
                    if (!found.TryGetValue(key, out var ep))
                    {
                        ep = new Endpoint { Address = remoteIp, Port = remotePort };
                        found[key] = ep;
                    }
                    if (outbound) ep.Sent++; else ep.Received++;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(addr);
            }

            log?.Invoke($"UDP-захват: серверов {found.Count}, пакетов {found.Values.Sum(e => e.Sent + e.Received)}");
        }
        catch (Exception ex)
        {
            log?.Invoke("UDP-захват не удался: " + ex.Message);
        }
        finally
        {
            if (handle != IntPtr.Zero && handle != new IntPtr(-1)) WinDivertClose(handle);
        }

        return found.Values.OrderByDescending(e => e.Sent + e.Received).ToList();
    }

    private static bool TryParseUdp(byte[] buf, int len, bool ipv6, out string? src, out int srcPort, out string? dst, out int dstPort)
    {
        src = null; dst = null; srcPort = 0; dstPort = 0;

        if (!ipv6)
        {
            if (len < 28) return false;
            var ihl = (buf[0] & 0x0F) * 4;
            if (ihl < 20 || len < ihl + 8) return false;
            if (buf[9] != 17) return false;                        // UDP
            src = new IPAddress(buf.Skip(12).Take(4).ToArray()).ToString();
            dst = new IPAddress(buf.Skip(16).Take(4).ToArray()).ToString();
            srcPort = (buf[ihl] << 8) | buf[ihl + 1];
            dstPort = (buf[ihl + 2] << 8) | buf[ihl + 3];
            return true;
        }

        if (len < 48 || buf[6] != 17) return false;                 // next header = UDP
        src = new IPAddress(buf.Skip(8).Take(16).ToArray()).ToString();
        dst = new IPAddress(buf.Skip(24).Take(16).ToArray()).ToString();
        srcPort = (buf[40] << 8) | buf[41];
        dstPort = (buf[42] << 8) | buf[43];
        return true;
    }

    public void Dispose() { }
}
