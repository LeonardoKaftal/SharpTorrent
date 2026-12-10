using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using SharpTorrent.Bencode;
using SharpTorrent.P2P;
using SharpTorrent.Tracker;
using SharpTorrent.Tracker.Dht;
using SharpTorrent.Tracker.Http;
using SharpTorrent.Tracker.Udp;
using SharpTorrent.Utils;
using static SharpTorrent.Utils.Utils;

namespace SharpTorrent.Torrent;

public class TorrentMetadata
{
    private string? _pathToDownloadFolder;
    public readonly string Announce;
    public readonly TorrentInfo Info;
    private readonly List<string> _announceList = [];
    private readonly byte[] _infoHash;
    private readonly string _peerId;
    private readonly ulong _torrentLength;
    private readonly ConcurrentDictionary<IPEndPoint, Peer>? _discoveredPeers;
    
    public TorrentMetadata(byte[] bencode,string? pathToDownloadFolder = null )
    {
        _pathToDownloadFolder = pathToDownloadFolder;
        var bencodeParser = new BencodeParser();
        var parsedDict =  bencodeParser.ParseBencode(bencode) as Dictionary<string, object> 
                         ?? throw new FormatException("Invalid torrent: parsed bencode is not a dict");
        
        // announce
        if (parsedDict.TryGetValue("announce", out var announce) && announce is string value) Announce = value;
        else throw new FormatException("Invalid torrent: announce field is missing or is not of the expected type");
        
        // infoMeta 
        if (parsedDict.TryGetValue("info", out var info) && info is Dictionary<string, object> infoDict)
            Info = new TorrentInfo(infoDict, _pathToDownloadFolder);
        else throw new FormatException("Invalid torrent: info dictionary is missing or is not of the expected type");
        
        // announce list
        if (parsedDict.TryGetValue("announce-list", out var announceList))
        {
            foreach (var innerListObject in (List<object>) announceList)
            {
                var innerList = (List<object>)innerListObject;
                // CHECK IF IS NOT A PRIVATE TRACKER
                foreach (var ann in innerList.Cast<string>().Where(ann => !ann.Contains("?passkey=")))
                {
                    _announceList.Add(ann);
                }
            }
        }

        _infoHash = bencodeParser.InfoBytes is { } infoBytes
            ? SHA1.HashData(infoBytes)
            : throw new FormatException("Invalid torrent: info dictionary bytes are missing");
        _peerId = GeneratePeerId();
        
        _torrentLength = Info.Length ?? Info.Files!.Select(file => file.Length).Aggregate(0UL, (acc, val) => acc + val);
    }

    public TorrentMetadata(
        byte[] infoDictionaryBytes,
        byte[] expectedInfoHash,
        string pathToDownloadFolder,
        ConcurrentDictionary<IPEndPoint, Peer> discoveredPeers)
    {
        if (expectedInfoHash.Length != 20 ||
            !SHA1.HashData(infoDictionaryBytes).AsSpan().SequenceEqual(expectedInfoHash))
        {
            throw new FormatException("Invalid torrent metadata: info hash did not match");
        }

        var parsedInfo = new BencodeParser().ParseBencode(infoDictionaryBytes) as Dictionary<string, object>
                         ?? throw new FormatException("Invalid torrent metadata: info dictionary is not a dictionary");
        _pathToDownloadFolder = pathToDownloadFolder;
        Announce = string.Empty;
        Info = new TorrentInfo(parsedInfo, pathToDownloadFolder);
        _infoHash = expectedInfoHash.ToArray();
        _peerId = GeneratePeerId();
        _torrentLength = Info.Length ?? Info.Files!.Select(file => file.Length).Aggregate(0UL, (acc, val) => acc + val);
        _discoveredPeers = discoveredPeers;
    }

    public TorrentMetadata(string pathToTorrent, string pathToDownloadFolder)
        : this(File.ReadAllBytes(pathToTorrent), pathToDownloadFolder) {}

    private async Task<ConcurrentDictionary<IPEndPoint, Peer>> GetPeers(int maxConns)
    {
        if (_discoveredPeers is not null) return _discoveredPeers;

        _announceList.Insert(0, Announce);
        const int port = 6881;
        
        var key = (uint) RandomNumberGenerator.GetInt32(1,int.MaxValue);
        var udpRequest = new UdpTrackerConnectionRequest(_infoHash, _peerId, left: _torrentLength, maxConns, key);
        var httpRequest = new HttpTrackerRequest(_infoHash, _peerId, port, 0, 0, left: _torrentLength, 0);
        var trackerManager = new TrackerManager(httpRequest, udpRequest);
        var trackerPeers = await trackerManager.AggregatePeersFromTrackers(maxConns, _announceList);
        if (trackerPeers.Count >= maxConns) return trackerPeers;

        Singleton.Logger.LogInformation(
            "Trackers found {PeerCount} peers, querying DHT for more",
            trackerPeers.Count);
        var dhtResult = await new DhtClient().GetPeersAsync(_infoHash, maxConns);
        return dhtResult switch
        {
            DhtPeersFound found => MergePeersDictionary(trackerPeers, found.Peers, maxConns),
            DhtLookupError error => LogDhtFailure(error, trackerPeers)
        };
    }

    private static ConcurrentDictionary<IPEndPoint, Peer> LogDhtFailure(
        DhtLookupError error,
        ConcurrentDictionary<IPEndPoint, Peer> peers)
    {
        Singleton.Logger.LogWarning("DHT peer lookup failed: {Error}", error.Message);
        return peers;
    }
    
    private string GeneratePeerId()
    {
        // generate random string of length 20
        var random = new Random();
        const string chars = "-abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        return new string(Enumerable
            .Repeat(chars, 20)
            .Select(s => s[random.Next(s.Length)])
            .ToArray());
    }

    private byte[][] SplitPieces()
    {
        var pieceCount = Info.Pieces.Length / 20;
        var piecesBuff = new byte[pieceCount][];

        for (var i = 0; i < pieceCount; i++)
        {
            piecesBuff[i] = Info.Pieces[(i * 20)..((i + 1) * 20)];
        }

        return piecesBuff;
    }

    
    public async Task<bool> Download(int maxConns)
    {
        if (_pathToDownloadFolder == null) throw new FormatException("Trying to download the torrent without specifying the base path for download");
        // for single torrent file path
        _pathToDownloadFolder = Path.Combine(_pathToDownloadFolder, ((Info.Name ?? "downloaded") + "_torrent"));
        var stateFilePath = Path.Combine(_pathToDownloadFolder, $".{Convert.ToHexString(_infoHash)}.state");
        _pathToDownloadFolder = Path.Combine(_pathToDownloadFolder, Info.Name ?? "download"); 
        
        
        var torrentFileList = new List<TorrentFile>();
         // multifiles torrent
        if (Info.Files != null) torrentFileList.AddRange(Info.Files);
        // single file torrent
        else torrentFileList.Add(new TorrentFile((ulong)Info.Length!, _pathToDownloadFolder));
        
        var peers = await GetPeers(maxConns);
        Singleton.Logger.LogInformation("Finished retrieving peers, found {Found} peers", peers.Count);
        if (peers.IsEmpty) return false;

        var splitPieces = SplitPieces();

        var peerManager = new PeerManager(peers, splitPieces, _infoHash, _peerId, _torrentLength, Info.PieceLength, torrentFileList, stateFilePath);
        return await peerManager.DownloadTorrent();
    }
}