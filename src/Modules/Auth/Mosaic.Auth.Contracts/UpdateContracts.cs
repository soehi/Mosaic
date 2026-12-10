namespace Mosaic.Auth.Contracts;

/// <summary>
/// A newer desktop release advertised by the configured server. The download address is always
/// derived from the current server origin so the update manifest never leaks an internal path.
/// </summary>
public sealed record ClientUpdateDto(string Version, string DownloadUrl);

/// <summary>
/// One-shot gate for the startup update check. The host creates one instance per process, so the
/// first caller wins and every later call is ignored; nothing is persisted or written to settings.
/// </summary>
public sealed class UpdateCheckGate
{
    private int _entered;

    public bool TryEnter() => Interlocked.Exchange(ref _entered, 1) == 0;
}
