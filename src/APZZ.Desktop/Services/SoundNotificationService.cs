using System.IO;
using System.Media;
using System.Windows;
using APZZ.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace APZZ.Desktop.Services;

public sealed class SoundNotificationService : ISoundNotificationService
{
    private readonly ILogger<SoundNotificationService> _logger;
    private static readonly Uri ActivateUri = new("pack://application:,,,/Assets/Sounds/godmode-activate.wav", UriKind.Absolute);
    private static readonly Uri DeactivateUri = new("pack://application:,,,/Assets/Sounds/godmode-deactivate.wav", UriKind.Absolute);
    private readonly object _playLock = new();
    private SoundPlayer? _activePlayer;

    public SoundNotificationService(ILogger<SoundNotificationService> logger)
    {
        _logger = logger;
    }

    public void PlayGodModeActivated(bool soundEnabled)
    {
        if (!soundEnabled) return;
        PlayPackAudioSafely(ActivateUri, "God Mode activation");
    }

    public void PlayGodModeDeactivated(bool soundEnabled)
    {
        if (!soundEnabled) return;
        PlayPackAudioSafely(DeactivateUri, "God Mode deactivation");
    }

    private void PlayPackAudioSafely(Uri resourceUri, string label)
    {
        try
        {
            var streamInfo = Application.GetResourceStream(resourceUri);
            if (streamInfo?.Stream is null)
            {
                _logger.LogDebug("Sound resource unavailable for {Label}: {Uri}", label, resourceUri);
                return;
            }

            var ms = new MemoryStream();
            using (streamInfo.Stream)
            {
                streamInfo.Stream.CopyTo(ms);
            }
            ms.Position = 0;

            lock (_playLock)
            {
                _activePlayer?.Stop();
                _activePlayer?.Dispose();
                _activePlayer = new SoundPlayer(ms);
                _activePlayer.Play();
            }
        }
        catch (Exception ex)
        {
            // Never crash application when audio device or Windows audio service is unavailable.
            _logger.LogDebug(ex, "Skipped {Label} audio playback due to audio subsystem state.", label);
        }
    }
}
