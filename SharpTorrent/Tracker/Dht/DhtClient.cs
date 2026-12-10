using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SharpTorrent.P2P;

namespace SharpTorrent.Tracker.Dht;

public sealed record DhtPeersFound(ConcurrentDictionary<IPEndPoint, Peer> Peers);

public sealed record DhtLookupError(string Message);

public union DhtLookupResult(DhtPeersFound, DhtLookupError);

public class DhtClient(
    IReadOnlyList<string>? bootstrapHosts = null,
    IReadOnlyList<IPEndPoint>? bootstrapEndpoints = null)
{
    private static readonly string[] DefaultBootstrapHosts =
    [
        "router.bittorrent.com",
        "router.utorrent.com",
        "dht.transmissionbt.com"
    ];

    private const int MaxNodeQueries = 40;
    private const int MaxPeerCount = 256;
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(30);
    private readonly IReadOnlyList<string> _bootstrapHosts = bootstrapHosts ?? DefaultBootstrapHosts;
    private readonly IReadOnlyList<IPEndPoint>? _bootstrapEndpoints = bootstrapEndpoints;

    public async Task<DhtLookupResult> GetPeersAsync(
        byte[] infoHash,
        int maxPeers,
        CancellationToken cancellationToken = default)
    {
        if (infoHash.Length != 20)
            throw new ArgumentException("A BitTorrent v1 info hash must contain exactly 20 bytes", nameof(infoHash));
        if (maxPeers <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxPeers), "Peer limit must be positive");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LookupTimeout);
        try
        {
            return await LookupPeersAsync(infoHash, maxPeers, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DhtLookupError("DHT peer lookup timed out");
        }
    }

    private async Task<DhtLookupResult> LookupPeersAsync(
        byte[] infoHash,
        int maxPeers,
        CancellationToken cancellationToken)
    {
        var bootstraps = _bootstrapEndpoints?.ToList() ?? await ResolveBootstrapNodesAsync(cancellationToken);
        if (bootstraps.Count == 0)
            return new DhtLookupError("Could not resolve any DHT bootstrap nodes");

        var nodeId = RandomNumberGenerator.GetBytes(20);
        var pending = bootstraps.Select(endpoint => new DhtNode(endpoint, new byte[20])).ToList();
        var pendingEndpoints = pending.Select(node => node.EndPoint).ToHashSet();
        var visited = new HashSet<IPEndPoint>();
        var peers = new ConcurrentDictionary<IPEndPoint, Peer>();

        for (var queryCount = 0; pending.Count > 0 && queryCount < MaxNodeQueries; queryCount++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nextIndex = FindClosestNodeIndex(pending, infoHash);
            var node = pending[nextIndex];
            pending.RemoveAt(nextIndex);
            pendingEndpoints.Remove(node.EndPoint);
            if (!visited.Add(node.EndPoint)) continue;

            var transactionId = RandomNumberGenerator.GetBytes(2);
            var query = DhtKrpcCodec.CreateGetPeersQuery(nodeId, infoHash, transactionId);
            var response = await QueryNodeAsync(node.EndPoint, query, transactionId, cancellationToken);
            if (response is null) continue;

            AddPeers(response.Peers, node.EndPoint.AddressFamily, peers, maxPeers);
            AddNodes(response.Nodes, AddressFamily.InterNetwork, pending, pendingEndpoints, visited);
            AddNodes(response.Nodes6, AddressFamily.InterNetworkV6, pending, pendingEndpoints, visited);
            if (peers.Count >= Math.Min(maxPeers, MaxPeerCount)) break;
        }

        return peers.IsEmpty
            ? new DhtLookupError("DHT lookup completed without finding peers")
            : new DhtPeersFound(peers);
    }

    private async Task<List<IPEndPoint>> ResolveBootstrapNodesAsync(CancellationToken cancellationToken)
    {
        var endpoints = new HashSet<IPEndPoint>();
        foreach (var host in _bootstrapHosts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
                foreach (var address in addresses)
                {
                    if (IsPublicAddress(address))
                        endpoints.Add(new IPEndPoint(address, 6881));
                }
            }
            catch (SocketException)
            {
                continue;
            }
        }
        return endpoints.ToList();
    }

    private static async Task<DhtGetPeersResponse?> QueryNodeAsync(
        IPEndPoint endPoint,
        byte[] query,
        byte[] transactionId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = new UdpClient(endPoint.AddressFamily);
            await client.SendAsync(query, endPoint, cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(QueryTimeout);

            while (true)
            {
                var response = await client.ReceiveAsync(timeout.Token);
                if (!response.RemoteEndPoint.Equals(endPoint)) continue;
                var parsed = DhtKrpcCodec.ParseGetPeersResponse(response.Buffer, transactionId);
                if (parsed is not null) return parsed;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static int FindClosestNodeIndex(IReadOnlyList<DhtNode> nodes, byte[] target)
    {
        var closestIndex = 0;
        for (var i = 1; i < nodes.Count; i++)
        {
            if (CompareDistance(nodes[i].NodeId, nodes[closestIndex].NodeId, target) < 0)
                closestIndex = i;
        }
        return closestIndex;
    }

    private static int CompareDistance(byte[] left, byte[] right, byte[] target)
    {
        for (var i = 0; i < target.Length; i++)
        {
            var leftDistance = (byte)(left[i] ^ target[i]);
            var rightDistance = (byte)(right[i] ^ target[i]);
            var comparison = leftDistance.CompareTo(rightDistance);
            if (comparison != 0) return comparison;
        }
        return 0;
    }

    private static void AddNodes(
        byte[]? compactNodes,
        AddressFamily addressFamily,
        List<DhtNode> pending,
        HashSet<IPEndPoint> pendingEndpoints,
        HashSet<IPEndPoint> visited)
    {
        if (compactNodes is null) return;
        var addressLength = addressFamily == AddressFamily.InterNetwork ? 4 : 16;
        var nodeLength = 20 + addressLength + 2;
        if (compactNodes.Length % nodeLength != 0) return;

        for (var offset = 0; offset < compactNodes.Length; offset += nodeLength)
        {
            var id = compactNodes.AsSpan(offset, 20).ToArray();
            var address = new IPAddress(compactNodes.AsSpan(offset + 20, addressLength));
            var portOffset = offset + 20 + addressLength;
            var port = (ushort)((compactNodes[portOffset] << 8) | compactNodes[portOffset + 1]);
            if (port == 0 || !IsPublicAddress(address)) continue;

            var endpoint = new IPEndPoint(address, port);
            if (visited.Contains(endpoint) || !pendingEndpoints.Add(endpoint)) continue;
            pending.Add(new DhtNode(endpoint, id));
        }
    }

    private static void AddPeers(
        IReadOnlyList<byte[]> compactPeers,
        AddressFamily addressFamily,
        ConcurrentDictionary<IPEndPoint, Peer> peers,
        int maxPeers)
    {
        foreach (var compactPeer in compactPeers)
        {
            try
            {
                var decodedPeers = addressFamily == AddressFamily.InterNetworkV6
                    ? Peer.GetPeers6FromCompactResponse(compactPeer)
                    : Peer.GetPeersFromCompactResponse(compactPeer);
                foreach (var peer in decodedPeers)
                {
                    if (peers.Count >= Math.Min(maxPeers, MaxPeerCount)) return;
                    if (IsPublicAddress(peer.Key.Address))
                        peers.TryAdd(peer.Key, peer.Value);
                }
            }
            catch (FormatException)
            {
                continue;
            }
        }
    }

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return false;

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var first = bytes[0];
            var second = bytes[1];
            return first != 0 &&
                   first != 10 &&
                   first != 127 &&
                   first < 224 &&
                   !(first == 169 && second == 254) &&
                   !(first == 172 && second is >= 16 and <= 31) &&
                   !(first == 192 && second == 168) &&
                   !(first == 100 && second is >= 64 and <= 127) &&
                   !(first == 192 && second == 0) &&
                   !(first == 192 && second == 2) &&
                   !(first == 198 && second is 18 or 19) &&
                   !(first == 198 && second == 51 && bytes[2] == 100) &&
                   !(first == 203 && second == 0 && bytes[2] == 113);
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 &&
               !address.IsIPv6LinkLocal &&
               !address.IsIPv6SiteLocal &&
               !address.IsIPv6Multicast &&
               (bytes[0] & 0xFE) != 0xFC &&
               !(bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8);
    }

    private sealed record DhtNode(IPEndPoint EndPoint, byte[] NodeId);
}
