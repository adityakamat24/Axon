using Axon.Core;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Axon.Perception;

/// <summary>
/// Best-effort "is someone ELSE recording?" probe for the hands-free follow-up window: enumerates the active
/// CAPTURE endpoints' WASAPI sessions and reports whether any session from ANOTHER process is actively
/// capturing — a Meet/Zoom/Discord call, OBS, a voice recorder. Axon's own sessions (the wake-word listener,
/// the ASR capture) are excluded by pid. Used as a DIRECTEDNESS guard: when the user is on a call, the words
/// after a reply are for the call, not for Axon, so the auto-listen window stays closed (the explicit wake
/// word still works). Any COM/driver hiccup returns false — the probe must never break the voice loop.
/// </summary>
public static class MicrophoneUsage
{
    public static bool IsAnotherAppCapturing()
    {
        try
        {
            uint ownPid = (uint)Environment.ProcessId;
            using var enumerator = new MMDeviceEnumerator();
            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    SessionCollection? sessions = device.AudioSessionManager?.Sessions;
                    if (sessions is null) continue;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        AudioSessionControl s = sessions[i];
                        if (s.State == AudioSessionState.AudioSessionStateActive &&
                            s.GetProcessID != 0 && s.GetProcessID != ownPid)
                        {
                            Logger.Log($"[Mic] another app is capturing (pid {s.GetProcessID}) — follow-up window stays closed");
                            return true;
                        }
                    }
                }
            }
        }
        catch
        {
            // Endpoint/COM enumeration can fail transiently (device churn) — treat as "mic free".
        }
        return false;
    }
}
