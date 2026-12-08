using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace LANCommander.Server.Data.Models
{
    /// <summary>
    /// An archive prepared for peer-to-peer transfers: the BitTorrent v2 torrent of the files inside it,
    /// and the archive file it was built from. <see cref="BaseModel.CreatedOn"/> and
    /// <see cref="BaseModel.CreatedBy"/> record when and by whom it was prepared.
    /// </summary>
    [Table("ArchiveTorrents")]
    public class ArchiveTorrent : BaseModel
    {
        public Guid ArchiveId { get; set; }
        [JsonIgnore]
        [ForeignKey(nameof(ArchiveId))]
        [InverseProperty(nameof(Models.Archive.Torrent))]
        public Archive? Archive { get; set; }

        /// <summary>The torrent's v2 info hash (SHA-256), lowercase hex. The tracker looks archives up by it.</summary>
        [MaxLength(64)]
        public string InfoHash { get; set; } = "";

        public int PieceLength { get; set; }

        /// <summary>Length of the archive file the torrent was built from.</summary>
        public long ArchiveLength { get; set; }

        /// <summary>Last write time (UTC) of the archive file the torrent was built from.</summary>
        public DateTime ArchiveLastWriteTimeUtc { get; set; }

        /// <summary>The bencoded, v2-only, private torrent, gzipped.</summary>
        [JsonIgnore]
        public byte[] Data { get; set; } = [];
    }
}
