using System;

namespace LANCommander.SDK.Models
{
    public class UploadInitRequest
    {
        public Guid StorageLocationId { get; set; }

        /// <summary>
        /// The size of the file about to be uploaded, in bytes. When given, the server refuses data past
        /// this length and checks the received size against it on completion.
        /// </summary>
        public long? TotalSize { get; set; }

        /// <summary>
        /// The object key of an existing archive whose file this upload replaces. The archive keeps its old
        /// file until a streamed upload completes. Leave empty to create a new archive.
        /// </summary>
        public string ObjectKey { get; set; }
    }
}
