using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using static SharpTorrent.Utils.Utils;

namespace SharpTorrent.Tracker.Udp;

public class UdpTrackerAnnounceRequest(
    uint transactionId,
    long connectionId,
    byte[] infoHash,
    string peerId,
    ulong downloaded,
    ulong left,
    ulong uploaded,
    uint key,
    int numWant,
    ushort port
    )
{
    private const int Action = 1;
    private const int Event = 0; // started
    private const uint IpAddress = 0;

    private byte[] FormAnnounceRequest()
    {
        if (infoHash.Length != 20)
            throw new ArgumentException("The torrent info hash must contain exactly 20 bytes", nameof(infoHash));

        var buffer = new byte[98];
        var offset = 0;
        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(offset, 8), connectionId);
        offset += 8;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, 4), Action);
        offset += 4;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset, 4), transactionId);
        offset += 4;
        infoHash.CopyTo(buffer.AsSpan(offset, 20));
        offset += 20;
        Encoding.ASCII.GetBytes(peerId, buffer.AsSpan(offset, 20));
        offset += 20;
        BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(offset, 8), downloaded);
        offset += 8;
        BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(offset, 8), left);
        offset += 8;
        BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(offset, 8), uploaded);
        offset += 8;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(offset, 4), Event);
        offset += 4;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset, 4), IpAddress);
        offset += 4;
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset, 4), key);
        offset += 4;
        BinaryPrimitives.WriteInt32BigEndian(
            buffer.AsSpan(offset, 4),
            numWant == int.MaxValue ? -1 : numWant);
        offset += 4;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(offset, 2), port);

        return buffer;
    }

    public async Task<UdpTrackerResult> SendAsync(UdpClient udpClient, IPEndPoint endPoint, string announce)
    {
        var bytes = FormAnnounceRequest();
        try
        {
            await udpClient.SendAsync(bytes, endPoint);
            var response = await UdpReceiveAsyncWithTimer(udpClient, 5);
            return response is null
                ? new UdpTrackerError(
                    UdpTrackerErrorKind.Timeout,
                    $"Tracker {announce} did not respond to the UDP announce request")
                : UdpTrackerAnnounceResponse.Parse(transactionId, response.Value.Buffer, endPoint.AddressFamily);
        }
        catch (SocketException exception)
        {
            return new UdpTrackerError(
                UdpTrackerErrorKind.NetworkFailure,
                $"UDP announce request to {announce} failed: {exception.Message}");
        }
    }
}