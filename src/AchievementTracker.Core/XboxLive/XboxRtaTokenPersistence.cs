using System;
using System.IO;
using System.Security.Cryptography;
using AchievementTracker.Core.Services;
using AchievementTracker.Core.Storage;

namespace AchievementTracker.Core.XboxLive;

/// <summary>
/// RTA-2 (audit round 2, CONFIRMED high — fixed 5 August 2026): persisting a ROTATED Xbox Live
/// refresh token is a durability concern, never part of authentication, and a failure to write it
/// must not travel back up the auth chain.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect this exists to prevent — "rotate and lose".</b> Microsoft rotates refresh tokens:
/// redeeming one yields a new one and invalidates the old. <c>XboxLiveAuth.StoreMsaTokens</c>
/// assigns the new token and then synchronously raises <c>RefreshTokenUpdated</c>, whose
/// production subscriber DPAPI-protects it and calls <see cref="SettingsStore.Save(AppSettings)"/>.
/// Since <c>0.51.45</c> that save RETHROWS after three attempts, and
/// <see cref="File.Replace(string,string,string)"/> throws <see cref="IOException"/> if any other
/// process merely holds <c>settings.json</c> open — an antivirus scan, a backup, a diagnostic read
/// (proven on this machine by an independent pass on 4 August 2026, not merely reasoned about).
/// </para>
/// <para>
/// That exception is outside <c>StoreMsaTokens</c>' parse-only catch filter, so it escaped through
/// the refresh grant into <c>RtaConnection.RunAsync</c>, where the auth await sits ABOVE
/// <c>_socketFactory()</c> — so no socket was ever built. The general catch then called
/// <c>InvalidateAuthHeader</c>, forcing the next cycle to re-mint, which made Microsoft rotate
/// AGAIN and invalidate the token before it. Each lap therefore burned a token: the newest lived
/// only in memory and the one on disk was already dead. And because an <see cref="IOException"/>
/// is not an unauthorized <c>XboxLiveAuthException</c>, <c>AuthRequired</c> never fired, so the
/// whole loop ran SILENTLY behind a tooltip reading "connecting…" while it destroyed the sign-in.
/// </para>
/// <para>
/// <b>Owner decision (5 August 2026), of three options offered — option 3.</b> The newest token is
/// KEPT in memory, so real-time unlocks keep working for the rest of the session; the failure is
/// surfaced on the amber Xbox banner rather than being silent; and the save is RETRIED later (at
/// the next rotation, and again at shutdown). The trigger is transient by nature, so a later
/// attempt usually succeeds and nothing is lost at all — where rolling the in-memory token back
/// would have guaranteed a reconnect for what is often a momentary file lock. The accepted
/// residual: a crash or power-off while a save is still pending still costs a reconnect, because
/// the valid token was only ever in memory.
/// </para>
/// <para>
/// <b>Not established as the cause of the 1 August 2026 token loss.</b> That incident lost the RTA
/// token AND the unrelated backup-folder setting together, which a failed atomic replace cannot do
/// (it leaves the previous file intact). This is a real mechanism that yields a similar symptom —
/// not evidence about that day. Do not merge the two stories.
/// </para>
/// </remarks>
public static class XboxRtaTokenPersistence
{
    /// <summary>
    /// The amber-banner text for a rotated token that could not be written. Deliberately says the
    /// app is still working and is retrying: this state is recoverable, and a warning that reads
    /// like a failure would push the owner into an unnecessary reconnect.
    /// </summary>
    public const string SaveFailedAlert =
        "Your Xbox sign-in was renewed but could not be saved — real-time unlocks are working " +
        "now, but you may need to reconnect after a restart. The app keeps retrying; this " +
        "usually clears on its own once whatever is holding the settings file lets go.";

    /// <summary>
    /// Protects and persists a freshly rotated refresh token. Returns <c>false</c> when the token
    /// is memory-only, which the caller holds and retries — it never throws for a persistence
    /// failure, because the token itself is perfectly good and authentication has not failed.
    /// </summary>
    /// <remarks>
    /// <b>This is the ONLY entry point, deliberately (0.51.62).</b> The first shape of this class
    /// also offered a no-token <c>TryRetryPendingSave(settings)</c> that simply re-saved the
    /// object, on the assumption the token was already inside it. Independent review found two
    /// ways that assumption breaks, and both ended with the warning cleared and no valid token on
    /// disk — the exact outcome this class exists to prevent:
    /// <list type="number">
    /// <item><description><b>The settings instance can be REPLACED between the failure and the
    /// retry.</b> <c>MainViewModel.OpenSettings</c> assigns a freshly loaded <see cref="AppSettings"/>
    /// and then calls <c>XboxViewModel.ReconfigureAsync</c>, which reassigns <c>_settings</c>
    /// BEFORE <c>DisposeRtaAsync</c> runs the retry. The retry therefore saved the newly loaded
    /// object — holding the OLD token — reported success, and cleared the banner.</description></item>
    /// <item><description><b>A DPAPI failure leaves nothing to retry at all.</b>
    /// <c>SettingsStore.SetXboxLiveRefreshToken</c> assigns only after <c>ProtectedData.Protect</c>
    /// returns, so a <see cref="CryptographicException"/> mutates nothing; a later no-token
    /// re-save of the unchanged object then succeeded and cleared the warning.</description></item>
    /// </list>
    /// Both dissolve by carrying the TOKEN rather than a "pending" flag: a retry is just this
    /// method called again with the same token against whatever settings object is current, which
    /// re-runs the protect and cannot report success without having stored it. Keep it that way —
    /// do not reintroduce a retry that saves without a token.
    /// </remarks>
    public static bool TryPersistRotatedToken(AppSettings settings, string refreshToken, string? path = null)
    {
        try
        {
            SettingsStore.SetXboxLiveRefreshToken(settings, refreshToken);
            // A rotation is proof of a working sign-in, which retroactively marks pre-flag
            // sign-ins (0.51.2's banner truth table depends on this).
            settings.XboxRtaWasConnected = true;
        }
        catch (CryptographicException ex)
        {
            // DPAPI refused to protect it: nothing was written into the settings object. The
            // caller keeps the token and retries the WHOLE operation, protect included — failing
            // the auth chain over it would restart the mint loop this class exists to end.
            Record(ex);
            return false;
        }

        try
        {
            if (path is null) SettingsStore.Save(settings);
            else SettingsStore.Save(settings, path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The filter is deliberately NARROW. Save already logs and rethrows the real cause, and
            // these two are the whole of "someone else has the file" — anything else (a serializer
            // fault, a programming error) is a bug that must still surface rather than be absorbed
            // into a banner that says "retrying".
            Record(ex);
            return false;
        }
    }

    /// <summary>
    /// The banner text that should be showing after a persistence attempt, given what is already
    /// there. Pure, so the rule is testable and lives in one place.
    /// </summary>
    /// <remarks>
    /// 0.51.62, from independent review: <c>ConnectionAlert</c> is ONE shared string with several
    /// writers (the OpenXBL auth path, the RTA reconnect banner, this). The first shape cleared
    /// only its own line — correctly — but still OVERWROTE whatever was there, so a token warning
    /// could bury an OpenXBL authentication alert and the later successful retry would then clear
    /// the survivor, losing the more urgent message entirely. That is only half of 0.51.41's rule:
    /// a composer must not stomp another composer's news, in EITHER direction. So this yields to a
    /// foreign alert — the failure is still recorded in diagnostics, the token is still held and
    /// retried, and if the foreign alert clears, the next attempt surfaces ours.
    /// </remarks>
    public static string NextAlert(string current, bool persisted)
    {
        if (!persisted)
            return current.Length == 0 || current == SaveFailedAlert ? SaveFailedAlert : current;
        return current == SaveFailedAlert ? "" : current;
    }

    private static void Record(Exception ex) => DiagnosticLog.Current.WriteException(
        "Xbox", "Rta.TokenSave", ex,
        message: "A rotated Xbox Live sign-in could not be saved; it is held in memory and will be retried.",
        severity: "Warning");
}
