using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using SharpTorrent.P2P.Message;
using SharpTorrent.Utils;

namespace SharpTorrent.P2P;

public class PeerConnection(Peer peer): IDisposable
{
    private const uint MaxMessageLength = 16 * 1024 * 1024;
    private readonly TcpClient _peerSocket = new();
    public readonly Peer ConnectedPeer = peer;
    public byte[] Bitfield { get; private set; } = [];
    public bool IsChocked;

    public void SetBitfield(byte[] bitfield, uint pieceCount)
    {
        var expectedLength = (int)((pieceCount + 7) / 8);
        if (bitfield.Length != expectedLength)
            throw new ProtocolViolationException("Peer sent a bitfield with an invalid length");
        Bitfield = bitfield;
    }

    public async Task<TorrentMessage> ReadMessageAsync(CancellationToken cancellationToken = default)
    {
        return await ReadMessageAsync(_peerSocket, cancellationToken);
    }

    public static async Task<TorrentMessage> ReadMessageAsync(
        TcpClient peerSocket,
        CancellationToken cancellationToken = default)
    {
        var lengthBuff = new byte[4];
        var received = 0;
        
        while (received < 4)
        {
            var segment = new ArraySegment<byte>(lengthBuff, received, lengthBuff.Length - received); 
            var bytesRead = await peerSocket
                .GetStream()
                .ReadAsync(segment, cancellationToken);
            
            if (bytesRead == 0)
                throw new InvalidOperationException("Connection closed by peer");
                
            received += bytesRead;
        }

        var messageLength = BinaryPrimitives.ReadUInt32BigEndian(lengthBuff);
        
        // keep alive
        if (messageLength == 0) return new TorrentMessage(lengthBuff);
        if (messageLength > MaxMessageLength)
            throw new ProtocolViolationException($"Peer message length {messageLength} exceeds the supported limit");

        var messageBuff = new byte[messageLength];
        received = 0;
        
        while (received < messageLength)
        {
            var segment = new ArraySegment<byte>(messageBuff, received, (int) messageLength - received);
            var bytesRead = await peerSocket
                .GetStream()
                .ReadAsync(segment, cancellationToken);
            
            
            if (bytesRead == 0)
                throw new ProtocolViolationException("Connection closed by peer");
                
            received += bytesRead;
        }
        
        var fullMessage = new byte[4 + messageLength];
        Array.Copy(lengthBuff, 0, fullMessage, 0, 4);
        Array.Copy(messageBuff, 0, fullMessage, 4, (int)messageLength);
        
        return new TorrentMessage(fullMessage);    
    }

    public async Task<TorrentMessage?> ReadMessageWithTimerAsync(TimeSpan timeout)
    {
        using var cancellationSource = new CancellationTokenSource(timeout);
        try
        {
            return await ReadMessageAsync(cancellationSource.Token);
        }
        catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
        {
            return null;
        }
    }
    
    public async Task EstablishConnection(byte[] infoHash, string clientPeerId, uint pieceCount)
    {
        Singleton.Logger.LogInformation("Trying to establish valid TCP connection with peer {Ip}", ConnectedPeer.ToString());
        
        // tcp connection with timer of 5 seconds
        var timer = Task.Delay(TimeSpan.FromSeconds(5));
        var connTask = _peerSocket.ConnectAsync(ConnectedPeer.Ip, ConnectedPeer.Port);

        var completedTask = await Task.WhenAny(connTask, timer);
        if (completedTask == timer) throw new ProtocolViolationException($"Can't connect with peer {ConnectedPeer.ToString()} because of timeout");

        await connTask;
        await HandshakePeer(_peerSocket.Client, infoHash, clientPeerId);
        await ReceiveBitfield(pieceCount);
        
        Singleton.Logger.LogInformation("Successfully established connection with peer {Ip}", ConnectedPeer.ToString());
    }

    private async Task HandshakePeer(Socket socket, byte[] infoHash, string peerId)
    {
        var timerTask = Task.Delay(TimeSpan.FromSeconds(5));
        Singleton.Logger.LogInformation("Trying to handshake peer {Ip}", ConnectedPeer.ToString());
        
        var handshakeTask = Handshake.HandshakePeer(socket, infoHash, peerId);
        var finishedTask = await Task.WhenAny(timerTask, handshakeTask);
        
        if (finishedTask == timerTask) 
            throw new TimeoutException("Handshake timeout");
            
        await handshakeTask; 
        
        Singleton.Logger.LogInformation("Received valid handshake from peer {Ip}", ConnectedPeer.ToString());
    }

    private async Task ReceiveBitfield(uint pieceCount)
    {
        Singleton.Logger.LogInformation("Trying to receive bitfield from {Ip}", ConnectedPeer.ToString());
        Bitfield = new byte[(int)((pieceCount + 7) / 8)];
        using var cancellationSource = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!cancellationSource.IsCancellationRequested)
        {
            TorrentMessage parsedMessage;
            try
            {
                parsedMessage = await ReadMessageAsync(cancellationSource.Token);
            }
            catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
            {
                break;
            }

            switch (parsedMessage.Type)
            {
                case MessageType.Bitfield:
                    SetBitfield(parsedMessage.Payload, pieceCount);
                    Singleton.Logger.LogInformation("Successfully received Bitfield from {Ip}", ConnectedPeer.ToString());
                    return;
                case MessageType.Have:
                    var index = parsedMessage.ParseHave();
                    if (index >= pieceCount)
                        throw new ProtocolViolationException("Peer sent a Have message with an invalid piece index");
                    SharpTorrent.P2P.Bitfield.SetPiece(Bitfield, index);
                    break;
                case MessageType.Choke:
                    IsChocked = true;
                    break;
                case MessageType.Unchoke:
                    IsChocked = false;
                    break;
            }
        }
    }
    
    public async Task SendMessageAsync(byte[] msg)
    {
        await _peerSocket
            .GetStream()
            .WriteAsync(msg);
    }

    public void Dispose()
    {
        _peerSocket?.Close();
        _peerSocket?.Dispose();
    }

}