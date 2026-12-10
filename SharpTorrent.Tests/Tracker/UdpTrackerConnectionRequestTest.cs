using System.Buffers.Binary;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using FluentAssertions;
using SharpTorrent.Tracker.Udp;
using Xunit;

namespace SharpTorrent.Tests.Tracker;

public class UdpTrackerConnectionRequestTest
{
    [Fact]
    public async Task SendAsyncPreservesTheFullTrackerConnectionId()
    {
        const long connectionId = 0x1122334455667788;
        using var tracker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)tracker.Client.LocalEndPoint!;

        var announceTask = Task.Run(async () =>
        {
            var connectRequest = await tracker.ReceiveAsync();
            var connectTransaction = BinaryPrimitives.ReadUInt32BigEndian(connectRequest.Buffer.AsSpan(12, 4));
            var connectResponse = new byte[16];
            BinaryPrimitives.WriteUInt32BigEndian(connectResponse.AsSpan(0, 4), 0);
            BinaryPrimitives.WriteUInt32BigEndian(connectResponse.AsSpan(4, 4), connectTransaction);
            BinaryPrimitives.WriteInt64BigEndian(connectResponse.AsSpan(8, 8), connectionId);
            await tracker.SendAsync(connectResponse, connectResponse.Length, connectRequest.RemoteEndPoint);

            var announceRequest = await tracker.ReceiveAsync();
            var receivedConnectionId = BinaryPrimitives.ReadInt64BigEndian(announceRequest.Buffer.AsSpan(0, 8));
            var announceTransaction = BinaryPrimitives.ReadUInt32BigEndian(announceRequest.Buffer.AsSpan(12, 4));
            var announceResponse = new byte[20];
            BinaryPrimitives.WriteUInt32BigEndian(announceResponse.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteUInt32BigEndian(announceResponse.AsSpan(4, 4), announceTransaction);
            BinaryPrimitives.WriteUInt32BigEndian(announceResponse.AsSpan(8, 4), 60);
            await tracker.SendAsync(announceResponse, announceResponse.Length, announceRequest.RemoteEndPoint);
            return receivedConnectionId;
        });

        var request = new UdpTrackerConnectionRequest(new byte[20], "-ST0001-abcdefghijkl", 0, 1, 1);
        var result = await request.SendAsync($"udp://127.0.0.1:{endpoint.Port}/announce");

        result.Value.Should().BeOfType<UdpTrackerError>()
            .Which.Kind.Should().Be(UdpTrackerErrorKind.NoPeers);
        (await announceTask).Should().Be(connectionId);
    }
}
