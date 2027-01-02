namespace LANCommander.SDK.Models
{
    /// <summary>
    /// Headers used by the streaming upload endpoints (<c>HEAD</c>/<c>PUT /api/Upload/{key}</c>).
    /// </summary>
    public static class UploadHeaders
    {
        /// <summary>
        /// On <c>PUT</c>, the byte position the request body starts at. On <c>HEAD</c> and on a 409 response,
        /// how many bytes the server holds, i.e. where the next <c>PUT</c> should start.
        /// </summary>
        public const string Offset = "Upload-Offset";

        /// <summary>The file's total size, when the server knows it.</summary>
        public const string Length = "Upload-Length";
    }
}
