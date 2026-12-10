using SharpTorrent.Bencode;

namespace SharpTorrent.Tracker.Dht;

public sealed record DhtGetPeersResponse(
    byte[] NodeId,
    byte[]? Nodes,
    byte[]? Nodes6,
    IReadOnlyList<byte[]> Peers);

public static class DhtKrpcCodec
{
    public static byte[] CreateGetPeersQuery(byte[] nodeId, byte[] infoHash, byte[] transactionId)
    {
        if (nodeId.Length != 20) throw new ArgumentException("DHT node IDs must contain 20 bytes", nameof(nodeId));
        if (infoHash.Length != 20) throw new ArgumentException("Torrent info hashes must contain 20 bytes", nameof(infoHash));
        if (transactionId.Length is < 1 or > 4)
            throw new ArgumentException("KRPC transaction IDs must contain 1 to 4 bytes", nameof(transactionId));

        var arguments = new Dictionary<string, object>
        {
            ["id"] = nodeId,
            ["info_hash"] = infoHash
        };
        var query = new Dictionary<string, object>
        {
            ["a"] = arguments,
            ["q"] = "get_peers",
            ["t"] = transactionId,
            ["v"] = "ST11",
            ["y"] = "q"
        };
        return new BencodeEncoder().EncodeToBencode(query);
    }

    public static DhtGetPeersResponse? ParseGetPeersResponse(byte[] message, byte[] transactionId)
    {
        try
        {
            var parsedMessage = new BencodeParser().ParseBencode(message) as Dictionary<string, object>;
            if (parsedMessage is null ||
                !parsedMessage.TryGetValue("t", out var transaction) ||
                transaction is not byte[] receivedTransaction ||
                !receivedTransaction.AsSpan().SequenceEqual(transactionId) ||
                !parsedMessage.TryGetValue("y", out var messageType) ||
                messageType is not string type ||
                type != "r" ||
                !parsedMessage.TryGetValue("r", out var responseValue) ||
                responseValue is not Dictionary<string, object> response ||
                !response.TryGetValue("id", out var nodeIdValue) ||
                nodeIdValue is not byte[] { Length: 20 } nodeId)
            {
                return null;
            }

            var nodes = response.TryGetValue("nodes", out var nodesValue) ? nodesValue as byte[] : null;
            var nodes6 = response.TryGetValue("nodes6", out var nodes6Value) ? nodes6Value as byte[] : null;
            var peers = response.TryGetValue("values", out var valuesValue) && valuesValue is List<object> values
                ? values.OfType<byte[]>().ToArray()
                : [];
            return new DhtGetPeersResponse(nodeId, nodes, nodes6, peers);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return null;
        }
    }
}
