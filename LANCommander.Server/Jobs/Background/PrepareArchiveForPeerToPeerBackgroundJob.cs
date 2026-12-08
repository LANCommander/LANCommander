using LANCommander.Server.Services.PeerToPeer;

namespace LANCommander.Server.Jobs.Background
{
    public class PrepareArchiveForPeerToPeerBackgroundJob
    {
        private readonly ArchivePeerToPeerService _peerToPeerService;

        public PrepareArchiveForPeerToPeerBackgroundJob(ArchivePeerToPeerService peerToPeerService)
        {
            _peerToPeerService = peerToPeerService;
        }

        /// <param name="preparedById">The user who asked for it, recorded as the torrent's creator.</param>
        public async Task Execute(Guid archiveId, Guid? preparedById = null)
        {
            await _peerToPeerService.PrepareAsync(archiveId, preparedById);
        }
    }
}
