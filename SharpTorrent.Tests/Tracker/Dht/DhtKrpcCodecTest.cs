using System.Collections.Generic;
using System.Linq;
using System.Net;
using FluentAssertions;
using SharpTorrent.Bencode;
using SharpTorrent.P2P;
using SharpTorrent.Tracker.Dht;
using Xunit;

namespace SharpTorrent.Tests.Tracker.Dht;

public class DhtKrpcCodecTest
{
    [Fact]
    public void CreateGetPeersQueryEncodesBinaryIds()
    {
        byte[] nodeId = Enumerable.Range(0, 20).Select(number => (byte)number).ToArray();
        byte[] infoHash = Enumerable.Range(20, 20).Select(number => (byte)number).ToArray();
        byte[] transactionId = [0x12, 0x34];

        var encoded = DhtKrpcCodec.CreateGetPeersQuery(nodeId, infoHash, transactionId);
        var query = new BencodeParser().ParseBencode(encoded).Should()
            .BeOfType<Dictionary<string, object>>().Subject;

        query["q"].Should().Be("get_peers");
        query["t"].Should().BeEquivalentTo(transactionId);
        var arguments = query["a"].Should().BeOfType<Dictionary<string, object>>().Subject;
        arguments["id"].Should().BeEquivalentTo(nodeId);
        arguments["info_hash"].Should().BeEquivalentTo(infoHash);
    }

    [Fact]
    public void ParseGetPeersResponseReturnsCompactPeerValues()
    {
        byte[] transactionId = [0x12, 0x34];
        byte[] nodeId = new byte[20];
        var peer = new Peer(null, IPAddress.Parse("192.0.2.1"), 51413);
        var response = new Dictionary<string, object>
        {
            ["t"] = transactionId,
            ["y"] = "r",
            ["r"] = new Dictionary<string, object>
            {
                ["id"] = nodeId,
                ["token"] = new byte[] { 0x80, 0x01 },
                ["values"] = new List<object> { Peer.SerializePeer(peer) }
            }
        };
        var encoded = new BencodeEncoder().EncodeToBencode(response);

        var parsed = DhtKrpcCodec.ParseGetPeersResponse(encoded, transactionId);

        parsed.Should().NotBeNull();
        parsed!.NodeId.Should().Equal(nodeId);
        parsed.Peers.Should().ContainSingle().Which.Should().Equal(Peer.SerializePeer(peer));
    }

    [Fact]
    public void ParseGetPeersResponseRejectsWrongTransactionId()
    {
        var response = new Dictionary<string, object>
        {
            ["t"] = new byte[] { 0, 1 },
            ["y"] = "r",
            ["r"] = new Dictionary<string, object> { ["id"] = new byte[20] }
        };
        var encoded = new BencodeEncoder().EncodeToBencode(response);

        DhtKrpcCodec.ParseGetPeersResponse(encoded, [0, 2]).Should().BeNull();
    }
}
