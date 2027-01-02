using System;

namespace LANCommander.SDK.Models
{
    public class UploadCompleteResponse
    {
        /// <summary>The upload's key, as returned by Init.</summary>
        public Guid Key { get; set; }

        /// <summary>The object key of the archive the file was stored as.</summary>
        public string ObjectKey { get; set; }

        public long Size { get; set; }
    }
}
