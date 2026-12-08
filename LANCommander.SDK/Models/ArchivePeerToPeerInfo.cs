using System;
using System.Collections.Generic;

namespace LANCommander.SDK.Models
{
    /// <summary>
    /// What a launcher needs to fetch an archive over peer-to-peer transfers: the torrent of the
    /// archive's files plus the entry metadata a torrent can't carry.
    /// </summary>
    public class ArchivePeerToPeerInfo
    {
        public Guid ArchiveId { get; set; }

        /// <summary>The torrent's BitTorrent v2 info hash, lowercase hex.</summary>
        public string InfoHash { get; set; }

        public int PieceLength { get; set; }

        /// <summary>The bencoded, v2-only, private torrent.</summary>
        public byte[] Torrent { get; set; }

        /// <summary>Directory entries of the archive, which a torrent can't represent. They end in '/'.</summary>
        public IEnumerable<string> Directories { get; set; }

        public IEnumerable<ArchivePeerToPeerFile> Files { get; set; }
    }

    public class ArchivePeerToPeerFile
    {
        /// <summary>The file's path in the torrent and the install directory, with '/' separators.</summary>
        public string Path { get; set; }

        public long Length { get; set; }

        /// <summary>The archive entry's CRC-32, as recorded in the install history.</summary>
        public uint Crc32 { get; set; }

        public DateTime LastWriteTime { get; set; }
    }
}
