using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using SharpTorrent.P2P;

namespace SharpTorrent.Tracker.Udp;

public sealed record UdpTrackerAnnounceResponse(
    uint TransactionId,
    uint Interval,
    ConcurrentDictionary<IPEndPoint, Peer> Peers)
{
    private const uint AnnounceAction = 1;

    public static UdpTrackerResult Parse(
        uint expectedTransactionId,
        byte[] response,
        AddressFamily addressFamily)
    {
        if (response.Length < 20)
            return new UdpTrackerError(
                UdpTrackerErrorKind.InvalidResponse,
                $"Tracker response was too small: expected at least 20 bytes, received {response.Length}");

        var action = BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(0, 4));
        if (action != AnnounceAction)
            return new UdpTrackerError(
                UdpTrackerErrorKind.InvalidResponse,
                $"Tracker response action should be {AnnounceAction}, received {action}");

        var transactionId = BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(4, 4));
        if (transactionId != expectedTransactionId)
            return new UdpTrackerError(
                UdpTrackerErrorKind.InvalidResponse,
                "Tracker response transaction ID did not match the request");

        var interval = BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(8, 4));
        var peersBytes = response[20..];
        try
        {
            var peers = addressFamily == AddressFamily.InterNetworkV6
                ? Peer.GetPeers6FromCompactResponse(peersBytes)
                : Peer.GetPeersFromCompactResponse(peersBytes);
            return new UdpTrackerAnnounceResponse(transactionId, interval, peers);
        }
        catch (FormatException exception)
        {
            return new UdpTrackerError(
                UdpTrackerErrorKind.InvalidResponse,
                $"Tracker response contained malformed peers: {exception.Message}");
        }
    }
}

public enum UdpTrackerErrorKind
{
    InvalidAnnounce,
    DnsFailure,
    Timeout,
    InvalidConnectionResponse,
    InvalidResponse,
    NetworkFailure,
    NoPeers
}

public sealed record UdpTrackerError(UdpTrackerErrorKind Kind, string Message);

public union UdpTrackerResult(UdpTrackerAnnounceResponse, UdpTrackerError);
