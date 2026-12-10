using Microsoft.Extensions.Logging;
using SharpTorrent.Torrent;
using SharpTorrent.Utils;

await Main();
return;

async Task Main()
{
    if (args.Length < 2)
    {
        Console.WriteLine("USAGE: SharpTorrent [TORRENT-PATH|INFOHASH] [DOWNLOAD-PATH] optional:[MAX-NUMBER-OF-CONNECTION]");
        return;
    }

    var exeDirectory = AppContext.BaseDirectory;
    var bannerPath = Path.Combine(exeDirectory, "Banner.txt");


    if (File.Exists(bannerPath))
    {
        foreach (var line in File.ReadLines(bannerPath))
        {
            Console.WriteLine(line);
        }
    }
    else
    {
        Singleton.Logger.LogWarning($"Banner.txt not found at: {bannerPath}");
    }

    var source = args[0];
    var downloadPath = args[1];
    if (!IsValidPath(downloadPath)) throw new ArgumentException("download path provided by argument is malformed");
    var isTorrentFile = File.Exists(source);
    var isInfoHash = TorrentInfoHash.TryParse(source, out var infoHash);
    if (!isTorrentFile && !isInfoHash)
        throw new ArgumentException("Input must be an existing torrent file or a 40-character hex/32-character base32 infohash");

    // default value
    var maxConns = 120;

    if (args.Length > 2)
    {
        if (int.TryParse(args[2], out var num)) maxConns = num;
        else Singleton.Logger.LogError("ERROR: impossible to parse maxConns parameter, USING DEFAULT VALUE");
    }
    if (maxConns <= 0) throw new ArgumentOutOfRangeException(nameof(maxConns), "Maximum connections must be positive");

    async Task<bool> DownloadOnce()
    {
        if (isTorrentFile)
        {
            var torrent = new TorrentMetadata(source, downloadPath);
            return await torrent.Download(maxConns);
        }

        return await new InfoHashDownloadService().DownloadAsync(infoHash, downloadPath, maxConns);
    }

    var isDownloaded = await DownloadOnce();
    // try one last time
    if (!isDownloaded)
    {
        Singleton.Logger.LogWarning("Attempting to download the torrent a second time");
        await DownloadOnce();
    }
}

bool IsValidPath(string path)
{
    if (string.IsNullOrWhiteSpace(path)) return false;
    
    try
    {
        Path.GetFullPath(path);
        return path.IndexOfAny(Path.GetInvalidPathChars()) == -1;
    } catch
    {
        return false;
    }
}
