using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SharpTorrent.P2P;
using static SharpTorrent.Utils.Utils;

namespace SharpTorrent.Tracker.Udp;

public class UdpTrackerConnectionRequest(byte[] infoHash, string peerId, ulong left, int peersWanted, uint key)
{
    private long _connectionId;

    public async Task<UdpTrackerResult> SendAsync(string announce)
    {
        if (!Uri.TryCreate(announce, UriKind.Absolute, out var uri) ||
            uri.Scheme != "udp" ||
            uri.Port is < 1 or > ushort.MaxValue)
        {
            return new UdpTrackerError(
                UdpTrackerErrorKind.InvalidAnnounce,
                $"Invalid UDP tracker URI: {announce}");
        }

        var transactionId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var connectionRequest = FormConnectionRequest(transactionId);
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(uri.Host);
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            return new UdpTrackerError(
                UdpTrackerErrorKind.DnsFailure,
                $"Could not resolve UDP tracker {announce}: {exception.Message}");
        }

        if (addresses.Length == 0)
        {
            return new UdpTrackerError(
                UdpTrackerErrorKind.DnsFailure,
                $"No addresses found for UDP tracker {announce}");
        }

        var responses = new List<UdpTrackerResult>();
        foreach (var address in addresses)
        {
            var endPoint = new IPEndPoint(address, uri.Port);
            try
            {
                using var udpClient = endPoint.AddressFamily == AddressFamily.InterNetwork
                    ? new UdpClient(AddressFamily.InterNetwork)
                    : new UdpClient(AddressFamily.InterNetworkV6);
                await udpClient.SendAsync(connectionRequest, endPoint);

                var receivedResponse = await UdpReceiveAsyncWithTimer(udpClient, 5);
                if (receivedResponse is null)
                {
                    return new UdpTrackerError(
                        UdpTrackerErrorKind.Timeout,
                        $"Tracker {announce} did not respond to the UDP connection request");
                }

                if (!TryReadConnectionId(receivedResponse.Value.Buffer, transactionId, out _connectionId))
                {
                    return new UdpTrackerError(
                        UdpTrackerErrorKind.InvalidConnectionResponse,
                        $"Tracker {announce} returned an invalid UDP connection response");
                }

                responses.Add(await GetAnnounceResponse(udpClient, endPoint, announce));
            }
            catch (SocketException exception)
            {
                return new UdpTrackerError(
                    UdpTrackerErrorKind.NetworkFailure,
                    $"UDP connection request to {announce} failed: {exception.Message}");
            }
        }

        return MergeAllIpv4AndIpv6Peers(responses);
    }

    private static byte[] FormConnectionRequest(uint transactionId)
    {
        const long protocolId = 0x41727101980L;
        var buffer = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(0, 8), protocolId);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(12, 4), transactionId);
        return buffer;
    }

    private static bool TryReadConnectionId(byte[] buffer, uint transactionId, out long connectionId)
    {
        connectionId = 0;
        if (buffer.Length != 16 ||
            BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(0, 4)) != 0 ||
            BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4, 4)) != transactionId)
        {
            return false;
        }

        connectionId = BinaryPrimitives.ReadInt64BigEndian(buffer.AsSpan(8, 8));
        return true;
    }

    private async Task<UdpTrackerResult> GetAnnounceResponse(
        UdpClient udpClient,
        IPEndPoint endPoint,
        string announce)
    {
        var transactionId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var announceRequest = new UdpTrackerAnnounceRequest(
            transactionId,
            _connectionId,
            infoHash,
            peerId,
            downloaded: 0,
            left,
            uploaded: 0,
            key,
            peersWanted,
            (ushort)endPoint.Port);

        return await announceRequest.SendAsync(udpClient, endPoint, announce);
    }

    private static UdpTrackerResult MergeAllIpv4AndIpv6Peers(List<UdpTrackerResult> responses)
    {
        ConcurrentDictionary<IPEndPoint, Peer> peers = [];
        UdpTrackerAnnounceResponse? firstSuccess = null;
        UdpTrackerError? lastError = null;

        foreach (var response in responses)
        {
            switch (response)
            {
                case UdpTrackerAnnounceResponse success:
                    firstSuccess ??= success;
                    peers = MergePeersDictionary(peers, success.Peers, int.MaxValue);
                    break;
                case UdpTrackerError error:
                    lastError = error;
                    break;
            }
        }

        if (!peers.IsEmpty && firstSuccess is not null)
            return new UdpTrackerAnnounceResponse(firstSuccess.TransactionId, firstSuccess.Interval, peers);

        return lastError ??
               new UdpTrackerError(UdpTrackerErrorKind.NoPeers, "UDP trackers returned no peers");
    }
}
