namespace LANCommander.SDK.Models
{
    public class UploadCompleteRequest
    {
        /// <summary>The size of the uploaded file, in bytes; the server checks what it received against it.</summary>
        public long Size { get; set; }
    }
}
