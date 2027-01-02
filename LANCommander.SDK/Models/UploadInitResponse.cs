using System;

namespace LANCommander.SDK.Models
{
    public class UploadInitResponse
    {
        /// <summary>Identifies the upload in the Chunk, streaming and Complete requests.</summary>
        public Guid Key { get; set; }

        /// <summary>
        /// The object key of the archive the file will be stored as. For a new archive this is the same as
        /// <see cref="Key"/>; when replacing an existing archive's file it's that archive's key. Servers that
        /// only take legacy chunks leave this empty.
        /// </summary>
        public string ObjectKey { get; set; }

        /// <summary>
        /// The largest piece, in bytes, the server wants when an upload falls back to being sent in pieces.
        /// Zero from servers that don't say.
        /// </summary>
        public long ChunkSize { get; set; }
    }
}
