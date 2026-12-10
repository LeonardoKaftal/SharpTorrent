using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using SharpTorrent.Bencode;
using SharpTorrent.P2P;
using SharpTorrent.P2P.Message;
using Xunit;

namespace SharpTorrent.Tests.P2P;

public class MetadataExchangeTest
{
    [Fact]
    public async Task FetchAsyncDownloadsAndVerifiesBep9Metadata()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var endpoint = (IPEndPoint)listener.LocalEndpoint;

        byte[] infoDictionary = new BencodeEncoder().EncodeToBencode(new Dictionary<string, object>
        {
            ["name"] = "file.bin",
            ["piece length"] = 4L,
            ["pieces"] = SHA1.HashData([1, 2, 3, 4]),
            ["length"] = 4L
        });
        byte[] infoHash = SHA1.HashData(infoDictionary);
        var peerTask = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await ServeMetadataAsync(peer, infoDictionary, infoHash, timeout.Token);
        }, timeout.Token);
        var peerInfo = new Peer(null, endpoint.Address, (ushort)endpoint.Port);

        var result = await new MetadataExchange().FetchAsync(
            peerInfo,
            infoHash,
            "-ST1100-abcdefghijkl",
            timeout.Token);

        await peerTask;
        result.Value.Should().BeOfType<MetadataReceived>().Which.InfoDictionary.Should().Equal(infoDictionary);
    }

    private static async Task ServeMetadataAsync(
        TcpClient client,
        byte[] infoDictionary,
        byte[] infoHash,
        CancellationToken cancellationToken)
    {
        var stream = client.GetStream();
        var clientHandshake = await ReadExactlyAsync(stream, 68, cancellationToken);
        (clientHandshake[25] & 0x10).Should().NotBe(0);

        var handshake = new byte[68];
        handshake[0] = 19;
        "BitTorrent protocol"u8.CopyTo(handshake.AsSpan(1, 19));
        handshake[25] = 0x10;
        infoHash.CopyTo(handshake, 28);
        Encoding.ASCII.GetBytes("-PEER00-abcdefghijkl").CopyTo(handshake, 48);
        await stream.WriteAsync(handshake, cancellationToken);

        var extensionHandshakeMessage = await ReadMessageBodyAsync(stream, cancellationToken);
        extensionHandshakeMessage[0].Should().Be((byte)MessageType.Extended);
        extensionHandshakeMessage[1].Should().Be(0);

        var extensionHandshake = new BencodeEncoder().EncodeToBencode(new Dictionary<string, object>
        {
            ["m"] = new Dictionary<string, object> { ["ut_metadata"] = 3L },
            ["metadata_size"] = (long)infoDictionary.Length
        });
        await SendExtendedAsync(stream, 0, extensionHandshake, cancellationToken);

        var requestMessage = await ReadMessageBodyAsync(stream, cancellationToken);
        requestMessage[0].Should().Be((byte)MessageType.Extended);
        requestMessage[1].Should().Be(3);
        var request = new BencodeParser().ParseBencode(requestMessage[2..])
            .Should().BeOfType<Dictionary<string, object>>().Subject;
        request["msg_type"].Should().Be(0L);
        request["piece"].Should().Be(0L);

        var dataHeader = new BencodeEncoder().EncodeToBencode(new Dictionary<string, object>
        {
            ["msg_type"] = 1L,
            ["piece"] = 0L,
            ["total_size"] = (long)infoDictionary.Length
        });
        var data = dataHeader.Concat(infoDictionary).ToArray();
        await SendExtendedAsync(stream, 1, data, cancellationToken);
    }

    private static async Task<byte[]> ReadMessageBodyAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var lengthBytes = await ReadExactlyAsync(stream, 4, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32BigEndian(lengthBytes);
        return await ReadExactlyAsync(stream, checked((int)length), cancellationToken);
    }

    private static async Task<byte[]> ReadExactlyAsync(
        NetworkStream stream,
        int length,
        CancellationToken cancellationToken)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return bytes;
    }

    private static async Task SendExtendedAsync(
        NetworkStream stream,
        byte extensionId,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        var message = new byte[payload.Length + 6];
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(0, 4), (uint)(payload.Length + 2));
        message[4] = (byte)MessageType.Extended;
        message[5] = extensionId;
        payload.CopyTo(message, 6);
        await stream.WriteAsync(message, cancellationToken);
    }
}
