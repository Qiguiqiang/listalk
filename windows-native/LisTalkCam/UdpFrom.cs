using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LisTalkCam;

/// <summary>
/// Sends from a chosen address of this PC. A phone that comes in through the VPN of the router belongs to none of
/// this PC's networks, so Windows answers it by the default route. Where a proxy or VPN program on this PC has taken
/// that over, the answer ends up there. A packet that names its own source address leaves through the adapter that
/// has the address, whatever the routes say.
/// </summary>
internal static unsafe class UdpFrom
{
    [StructLayout(LayoutKind.Sequential)] private struct Piece { public uint Length; public byte* Data; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public byte* To; public int ToLength; public Piece* Pieces; public uint Count; public Piece Control; public uint Flags; }
    // WSACMSGHDR (IPPROTO_IP, IP_PKTINFO) and IN_PKTINFO behind it, on 64-bit Windows.
    [StructLayout(LayoutKind.Sequential)] private struct Source { public nint Length; public int Level, Type; public uint Address, Adapter; }
    [DllImport("ws2_32.dll", SetLastError = true)] private static extern int WSASendMsg(SafeHandle socket, Message* message, uint flags, out uint sent, nint overlapped, nint done);
    [DllImport("iphlpapi.dll")] private static extern int GetBestInterface(uint to, out uint adapter);

    public static bool Possible { get; } = OperatingSystem.IsWindows() && sizeof(nint) == 8;

    /// <returns>False when this PC no longer has that address, or cannot send from it.</returns>
    public static bool Send(Socket socket, byte[] data, IPEndPoint to, IPAddress from)
    {
        var address = to.Serialize();
        byte* name = stackalloc byte[address.Size];
        for (int i = 0; i < address.Size; i++) name[i] = address[i];
        var source = new Source { Length = sizeof(Source), Type = 19, Address = Number(from) };
        fixed (byte* bytes = data)
        {
            var piece = new Piece { Length = (uint)data.Length, Data = bytes };
            var message = new Message
            {
                To = name, ToLength = address.Size, Pieces = &piece, Count = 1,
                Control = new Piece { Length = (uint)sizeof(Source), Data = (byte*)&source },
            };
            return WSASendMsg(socket.SafeHandle, &message, 0, out uint sent, 0, 0) == 0 && sent == data.Length;
        }
    }

    /// <summary>The adapter Windows would take, or 0.</summary>
    public static uint Adapter(IPAddress to) => GetBestInterface(Number(to), out uint adapter) == 0 ? adapter : 0;

    private static uint Number(IPAddress ip) => BitConverter.ToUInt32(ip.GetAddressBytes());
}
