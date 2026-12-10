using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using SharpTorrent.Bencode;
using SharpTorrent.P2P;
using SharpTorrent.Tracker.Dht;
using Xunit;

namespace SharpTorrent.Tests.Tracker.Dht;

public class DhtClientTest
{
    [Fact]
    public async Task GetPeersAsyncQueriesBootstrapAndReturnsCompactPeers()
    {
        using var bootstrap = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var endpoint = (IPEndPoint)bootstrap.Client.LocalEndPoint!;
        var peer = new Peer(null, IPAddress.Parse("8.8.8.8"), 51413);
        var bootstrapTask = Task.Run(async () =>
        {
            var request = await bootstrap.ReceiveAsync(timeout.Token);
            var query = new BencodeParser().ParseBencode(request.Buffer)
                as Dictionary<string, object>;
            query.Should().NotBeNull();
            query!["q"].Should().Be("get_peers");
            var transactionId = query["t"].Should().BeOfType<byte[]>().Subject;

            var response = new Dictionary<string, object>
            {
                ["t"] = transactionId,
                ["y"] = "r",
                ["r"] = new Dictionary<string, object>
                {
                    ["id"] = new byte[20],
                    ["values"] = new List<object> { Peer.SerializePeer(peer) }
                }
            };
            var encoded = new BencodeEncoder().EncodeToBencode(response);
            await bootstrap.SendAsync(encoded, encoded.Length, request.RemoteEndPoint);
        }, timeout.Token);

        var result = await new DhtClient(bootstrapEndpoints: [endpoint])
            .GetPeersAsync(new byte[20], 1, timeout.Token);

        await bootstrapTask;
        var peers = result.Value.Should().BeOfType<DhtPeersFound>().Subject.Peers;
        peers.Should().ContainKey(new IPEndPoint(peer.Ip, peer.Port));
    }
}
