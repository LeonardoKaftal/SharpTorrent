using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System;
using System.Threading.Tasks;
using FluentAssertions;
using SharpTorrent.Disk;
using SharpTorrent.P2P;
using SharpTorrent.P2P.Piece;
using SharpTorrent.Torrent;
using Xunit;

namespace SharpTorrent.Tests.Disk;

public class DiskManagerTest
{
    [Fact]
    public async Task DiskManager_ReadsAndWritesUsingTheSameFileStream()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var filePath = Path.Combine(root, "piece.bin");
        var statePath = Path.Combine(root, ".state");
        byte[] piece = [1, 2, 3, 4];

        try
        {
            using var manager = new DiskManager([new TorrentFile(4, filePath)], statePath, 1, 4);

            await manager.WritePieceToDisk(new PieceResult(0, piece));
            var result = await manager.ReadPieceFromDisk(0, 0, 4);

            result.Buf.Should().Equal(piece);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PeerManager_ClearsResumeBitForPieceWithInvalidHash()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var filePath = Path.Combine(root, "piece.bin");
        var statePath = Path.Combine(root, ".state");
        byte[] expectedPiece = [1, 2, 3, 4];
        await File.WriteAllBytesAsync(filePath, [4, 3, 2, 1]);
        await File.WriteAllBytesAsync(statePath, [0x80]);

        try
        {
            var peerManager = new PeerManager(
                new ConcurrentDictionary<IPEndPoint, Peer>(),
                [SHA1.HashData(expectedPiece)],
                new byte[20],
                "-ST0001-abcdefghijkl",
                4,
                4,
                [new TorrentFile(4, filePath)],
                statePath);

            (await peerManager.DownloadTorrent()).Should().BeFalse();
            (await File.ReadAllBytesAsync(statePath)).Should().Equal([0]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
