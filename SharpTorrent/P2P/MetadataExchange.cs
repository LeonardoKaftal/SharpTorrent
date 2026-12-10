using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using SharpTorrent.Bencode;
using SharpTorrent.P2P.Message;
using SharpTorrent.Tracker.Dht;
using SharpTorrent.Utils;

namespace SharpTorrent.P2P;

public sealed record MetadataReceived(byte[] InfoDictionary);

public sealed record MetadataExchangeError(string Message);

public union MetadataExchangeResult(MetadataReceived, MetadataExchangeError);

public class MetadataExchange
{
    private const byte LocalUtMetadataId = 1;
    private const int MetadataBlockSize = 16 * 1024;
    private const int MaxMetadataSize = 16 * 1024 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(10);

    public async Task<MetadataExchangeResult> FetchAsync(
        Peer peer,
        byte[] infoHash,
        string peerId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            using var client = new TcpClient(peer.Ip.AddressFamily);
            await client.ConnectAsync(peer.Ip, peer.Port, timeout.Token);

            var handshake = await Handshake.HandshakePeer(
                client.Client,
                infoHash,
                peerId,
                enableExtensions: true,
                timeout.Token);
            if ((handshake[25] & 0x10) == 0)
                return new MetadataExchangeError("Peer does not support the extension protocol");

            var extensionHandshake = new Dictionary<string, object>
            {
                ["m"] = new Dictionary<string, object> { ["ut_metadata"] = (long)LocalUtMetadataId },
                ["v"] = "SharpTorrent 11"
            };
            await SendExtendedAsync(client, 0, new BencodeEncoder().EncodeToBencode(extensionHandshake), cancellationToken);

            var extension = await ReadMetadataExtensionAsync(client, cancellationToken);
            if (extension is null)
                return new MetadataExchangeError("Peer did not advertise valid ut_metadata support");

            var metadata = new byte[extension.MetadataSize];
            var pieceCount = (metadata.Length + MetadataBlockSize - 1) / MetadataBlockSize;
            for (var piece = 0; piece < pieceCount; piece++)
            {
                var request = new Dictionary<string, object>
                {
                    ["msg_type"] = 0L,
                    ["piece"] = (long)piece
                };
                await SendExtendedAsync(
                    client,
                    extension.ExtensionId,
                    new BencodeEncoder().EncodeToBencode(request),
                    cancellationToken);

                var pieceData = await ReadMetadataPieceAsync(client, piece, metadata.Length, cancellationToken);
                if (pieceData is null)
                    return new MetadataExchangeError($"Peer rejected or malformed metadata piece {piece}");

                pieceData.CopyTo(metadata, piece * MetadataBlockSize);
            }

            if (!System.Security.Cryptography.SHA1.HashData(metadata).AsSpan().SequenceEqual(infoHash))
                return new MetadataExchangeError("Peer metadata did not match the requested info hash");

            if (new BencodeParser().ParseBencode(metadata) is not Dictionary<string, object>)
                return new MetadataExchangeError("Peer metadata was not a bencoded info dictionary");

            return new MetadataReceived(metadata);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new MetadataExchangeError("Timed out while fetching peer metadata");
        }
        catch (Exception exception) when (exception is
                   SocketException or IOException or
                   FormatException or InvalidOperationException or ArgumentException)
        {
            return new MetadataExchangeError(exception.Message);
        }
    }

    private static async Task<MetadataExtension?> ReadMetadataExtensionAsync(
        TcpClient client,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < 16; i++)
        {
            var message = await ReadMessageWithTimeoutAsync(client, cancellationToken);
            if (message is null) return null;
            if (message.Type != MessageType.Extended || message.Payload.Length < 2 || message.Payload[0] != 0)
                continue;

            var handshake = new BencodeParser().ParseBencode(message.Payload[1..]) as Dictionary<string, object>;
            if (handshake is null ||
                !handshake.TryGetValue("m", out var extensionsValue) ||
                extensionsValue is not Dictionary<string, object> extensions ||
                !extensions.TryGetValue("ut_metadata", out var extensionIdValue) ||
                extensionIdValue is not long extensionId ||
                extensionId is < 1 or > byte.MaxValue ||
                !handshake.TryGetValue("metadata_size", out var sizeValue) ||
                sizeValue is not long metadataSize ||
                metadataSize is < 1 or > MaxMetadataSize)
            {
                return null;
            }

            return new MetadataExtension((byte)extensionId, (int)metadataSize);
        }
        return null;
    }

    private static async Task<byte[]?> ReadMetadataPieceAsync(
        TcpClient client,
        int expectedPiece,
        int metadataSize,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < 32; i++)
        {
            var message = await ReadMessageWithTimeoutAsync(client, cancellationToken);
            if (message is null || message.Type != MessageType.Extended ||
                message.Payload.Length < 2 || message.Payload[0] != LocalUtMetadataId)
            {
                continue;
            }

            var payload = message.Payload.AsSpan(1).ToArray();
            var header = new BencodeParser().ParseBencodePrefix(payload, out var headerLength)
                as Dictionary<string, object>;
            if (header is null ||
                !header.TryGetValue("msg_type", out var messageTypeValue) ||
                messageTypeValue is not long messageType ||
                !header.TryGetValue("piece", out var pieceValue) ||
                pieceValue is not long piece ||
                piece != expectedPiece)
            {
                continue;
            }

            if (messageType == 2) return null;
            if (messageType != 1 ||
                !header.TryGetValue("total_size", out var sizeValue) ||
                sizeValue is not long totalSize ||
                totalSize != metadataSize)
            {
                continue;
            }

            var expectedLength = Math.Min(MetadataBlockSize, metadataSize - expectedPiece * MetadataBlockSize);
            var data = payload.AsSpan(headerLength).ToArray();
            return data.Length == expectedLength ? data : null;
        }
        return null;
    }

    private static async Task SendExtendedAsync(
        TcpClient client,
        byte extensionId,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        var messagePayload = new byte[payload.Length + 1];
        messagePayload[0] = extensionId;
        payload.CopyTo(messagePayload, 1);
        var serialized = new TorrentMessage(MessageType.Extended, messagePayload).Serialize();
        await client.GetStream().WriteAsync(serialized, cancellationToken);
    }

    private static async Task<TorrentMessage?> ReadMessageWithTimeoutAsync(
        TcpClient client,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MessageTimeout);
        try
        {
            return await PeerConnection.ReadMessageAsync(client, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private sealed record MetadataExtension(byte ExtensionId, int MetadataSize);
}
