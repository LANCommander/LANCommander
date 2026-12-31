using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using LANCommander.SDK.Models;
using LANCommander.SDK.Services;

namespace LANCommander.SDK.SaveSync;

/// <summary>The server calls save syncing needs, for the signed in profile.</summary>
public interface ISaveRemote
{
    Task<Guid> GetUserIdAsync();

    /// <returns>Null when the profile has no save for the game.</returns>
    Task<GameSave> GetLatestAsync(Guid gameId);

    Task<FileInfo> DownloadLatestAsync(Guid gameId);

    Task<GameSave> UploadAsync(string installDirectory, Guid gameId);
}

public class SaveRemote(SaveClient saveClient, ProfileClient profileClient) : ISaveRemote
{
    public async Task<Guid> GetUserIdAsync() => (await profileClient.GetAsync()).Id;

    public async Task<GameSave> GetLatestAsync(Guid gameId)
    {
        try
        {
            return await saveClient.GetLatestAsync(gameId);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task<FileInfo> DownloadLatestAsync(Guid gameId) => saveClient.DownloadLatestAsync(gameId, _ => { }, () => { });

    public Task<GameSave> UploadAsync(string installDirectory, Guid gameId) => saveClient.UploadAsync(installDirectory, gameId);
}
