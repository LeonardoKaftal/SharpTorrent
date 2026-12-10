using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using SharpTorrent.P2P;
using SharpTorrent.Tracker.Dht;
using SharpTorrent.Utils;

namespace SharpTorrent.Torrent;

public class InfoHashDownloadService(
    DhtClient? dhtClient = null,
    MetadataExchange? metadataExchange = null)
{
    private const int MaxMetadataPeersToTry = 16;
    private readonly DhtClient _dhtClient = dhtClient ?? new DhtClient();
    private readonly MetadataExchange _metadataExchange = metadataExchange ?? new MetadataExchange();

    public async Task<bool> DownloadAsync(
        byte[] infoHash,
        string downloadPath,
        int maxConnections,
        CancellationToken cancellationToken = default)
    {
        var lookup = await _dhtClient.GetPeersAsync(infoHash, maxConnections, cancellationToken);
        switch (lookup)
        {
            case DhtLookupError error:
                Singleton.Logger.LogWarning("DHT peer lookup failed: {Error}", error.Message);
                return false;
            case DhtPeersFound found:
                Singleton.Logger.LogInformation("DHT found {PeerCount} peers", found.Peers.Count);
                var metadataPeerId = CreatePeerId();
                foreach (var peer in found.Peers.Values.Take(MaxMetadataPeersToTry))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = await _metadataExchange.FetchAsync(
                        peer,
                        infoHash,
                        metadataPeerId,
                        cancellationToken);
                    switch (result)
                    {
                        case MetadataReceived metadata:
                            try
                            {
                                var torrent = new TorrentMetadata(
                                    metadata.InfoDictionary,
                                    infoHash,
                                    downloadPath,
                                    found.Peers);
                                return await torrent.Download(maxConnections);
                            }
                            catch (Exception exception) when (exception is FormatException or NotSupportedException)
                            {
                                Singleton.Logger.LogError(
                                    "Metadata for infohash {InfoHash} cannot be downloaded: {Error}",
                                    Convert.ToHexString(infoHash),
                                    exception.Message);
                                return false;
                            }
                        case MetadataExchangeError metadataError:
                            Singleton.Logger.LogDebug(
                                "Peer {Peer} did not provide usable torrent metadata: {Error}",
                                peer,
                                metadataError.Message);
                            break;
                    }
                }

                Singleton.Logger.LogWarning("Could not retrieve torrent metadata from any discovered peer");
                return false;
            default:
                throw new InvalidOperationException("Unhandled DHT lookup result");
        }
    }

    private static string CreatePeerId()
    {
        return "-ST1100-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
    }
}
