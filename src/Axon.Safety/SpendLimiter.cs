using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Axon.Core;
using Axon.Storage;
using Microsoft.Data.Sqlite;

namespace Axon.Safety;

/// <summary>
/// Hard daily money cap (AXON_PRD.md §12 layer 3), backed by the <c>spend</c> table created by
/// <see cref="AxonDatabase"/>.
///
/// <para><b>Ownership.</b> This type is constructed and owned exclusively by the host process. It is
/// deliberately <em>never</em> wrapped as an <c>ITool</c> and never published to the model: the agent
/// cannot call <see cref="TryReserveAsync"/>, <see cref="CommitAsync"/>, or otherwise see or move the
/// cap. The cap is enforced by the host out-of-band of the model's reasoning, so a poisoned or
/// jailbroken agent cannot spend its way around it.</para>
///
/// <para><b>State.</b> One row per UTC calendar day, keyed by <c>day</c> in <c>yyyy-MM-dd</c> form.
/// <c>usd</c> is the running total for that day stored as an invariant-culture decimal string, and
/// <c>hmac</c> seals the pair so an external writer cannot silently rewrite the running total:</para>
/// <code>hmac = HMACSHA256( appKey, UTF8( day || "|" || usd ) )  // lowercase hex</code>
/// <para>The HMAC message uses exactly the bytes that are persisted (the same canonical <c>usd</c>
/// text that is written to the row), so what we sign is byte-identical to what we later re-read and
/// re-verify. On read, if the recomputed HMAC does not match the stored one the row is treated as
/// <b>tampered</b> and the operation throws (fail-closed: a tampered ledger denies spend rather than
/// trusting an attacker-supplied total).</para>
///
/// <para><b>Serializability.</b> <see cref="CommitAsync"/> performs its read-modify-write inside a
/// single <see cref="AxonDatabase.WithConnection{T}(Func{SqliteConnection,T})"/> callback, which the
/// database serializes behind its connection lock. Two concurrent commits therefore cannot interleave
/// and lose an increment — each observes the other's committed total.</para>
/// </summary>
public sealed class SpendLimiter : ISpendLimiter
{
    private readonly AxonDatabase _database;
    private readonly IAppKeyProvider _appKeyProvider;

    /// <inheritdoc />
    public decimal DailyCapUsd { get; }

    /// <param name="database">Shared SQLite store that owns the <c>spend</c> table and the connection lock.</param>
    /// <param name="appKeyProvider">Supplies the DPAPI-protected HMAC key that seals each day's total.</param>
    /// <param name="dailyCapUsd">The per-UTC-day spend cap, in USD (from settings). Must be non-negative.</param>
    public SpendLimiter(AxonDatabase database, IAppKeyProvider appKeyProvider, decimal dailyCapUsd)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(appKeyProvider);
        if (dailyCapUsd < 0m)
            throw new ArgumentOutOfRangeException(nameof(dailyCapUsd), dailyCapUsd, "Daily cap must be non-negative.");

        _database = database;
        _appKeyProvider = appKeyProvider;
        DailyCapUsd = dailyCapUsd;
    }

    /// <inheritdoc />
    public Task<decimal> SpentTodayAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        string day = TodayUtc();

        byte[] key = _appKeyProvider.GetAuditHmacKey();
        try
        {
            decimal spent = _database.WithConnection(conn => ReadVerifiedTotal(conn, day, key));
            return Task.FromResult(spent);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Pure pre-check: it reads (and verifies) today's committed total but does <b>not</b> mutate the
    /// ledger. A reservation is not a hold; the caller commits the actual cost via
    /// <see cref="CommitAsync"/> once the spend has occurred.
    /// </remarks>
    public Task<bool> TryReserveAsync(decimal estimatedUsd, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // A negative estimate could otherwise be used to "reserve" headroom; reject it outright.
        if (estimatedUsd < 0m)
            throw new ArgumentOutOfRangeException(nameof(estimatedUsd), estimatedUsd, "Estimated spend must be non-negative.");

        string day = TodayUtc();

        byte[] key = _appKeyProvider.GetAuditHmacKey();
        try
        {
            decimal spent = _database.WithConnection(conn => ReadVerifiedTotal(conn, day, key));
            // Strictly greater-than the cap is a denial; spending up to and including the cap is allowed.
            bool allowed = spent + estimatedUsd <= DailyCapUsd;
            return Task.FromResult(allowed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Atomically adds <paramref name="actualUsd"/> to today's running total and re-signs the HMAC.
    /// The read-add-write executes inside one serialized database callback, so concurrent commits
    /// accumulate without losing an increment.
    /// </remarks>
    public Task CommitAsync(decimal actualUsd, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (actualUsd < 0m)
            throw new ArgumentOutOfRangeException(nameof(actualUsd), actualUsd, "Committed spend must be non-negative.");

        string day = TodayUtc();

        byte[] key = _appKeyProvider.GetAuditHmacKey();
        try
        {
            _database.WithConnection(conn =>
            {
                // Read + verify the existing total (throws if a row exists but its HMAC is forged), then
                // add this commit and persist the freshly-signed row. All inside one serialized callback.
                decimal current = ReadVerifiedTotal(conn, day, key);
                decimal updated = current + actualUsd;

                string usdText = FormatUsd(updated);
                string hmac = ComputeHmac(key, day, usdText);

                using var upsert = conn.CreateCommand();
                // The row may not exist yet (first spend of the day); UPSERT covers both cases atomically.
                upsert.CommandText =
                    "INSERT INTO spend (day, usd, hmac) VALUES ($day, $usd, $hmac) " +
                    "ON CONFLICT(day) DO UPDATE SET usd = excluded.usd, hmac = excluded.hmac;";
                upsert.Parameters.AddWithValue("$day", day);
                upsert.Parameters.AddWithValue("$usd", usdText);
                upsert.Parameters.AddWithValue("$hmac", hmac);
                upsert.ExecuteNonQuery();
            });

            return Task.CompletedTask;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Reads the verified running total for <paramref name="day"/>. Returns <c>0</c> if no row exists.
    /// Throws <see cref="SpendLedgerTamperedException"/> if a row exists but its stored HMAC does not
    /// match the recomputed HMAC over <c>day || "|" || usd</c> (an external/poisoned writer rewrote it),
    /// or if the persisted <c>usd</c> text is not a parseable invariant decimal.
    /// </summary>
    private static decimal ReadVerifiedTotal(SqliteConnection conn, string day, byte[] key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT usd, hmac FROM spend WHERE day = $day LIMIT 1;";
        cmd.Parameters.AddWithValue("$day", day);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return 0m; // No spend recorded for today.

        string usdText = reader.GetString(0);
        string storedHmac = reader.GetString(1);

        // Tamper-evidence: the HMAC is recomputed over the exact persisted usd text. A silent rewrite of
        // the running total (or the mac itself) cannot reproduce a valid mac without the DPAPI key.
        string expectedHmac = ComputeHmac(key, day, usdText);
        if (!FixedTimeEquals(storedHmac, expectedHmac))
            throw new SpendLedgerTamperedException(day);

        // Only after the HMAC verifies do we trust the value enough to parse it.
        if (!decimal.TryParse(usdText, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal usd))
            throw new SpendLedgerTamperedException(day);

        return usd;
    }

    /// <summary>Today's UTC calendar day as <c>yyyy-MM-dd</c> (invariant culture).</summary>
    private static string TodayUtc() =>
        DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// Canonical invariant-culture decimal text for the running total. We round-trip through
    /// <see cref="decimal.Parse(string, NumberStyles, IFormatProvider)"/> on read, so the only constraint
    /// is that the same numeric value always serializes to the same string we then sign.
    /// </summary>
    private static string FormatUsd(decimal value) =>
        value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// <c>hmac = HMACSHA256( key, UTF8( day || "|" || usdText ) )</c>, returned as lowercase hex. The
    /// '|' separator is unambiguous because <c>day</c> is fixed-width <c>yyyy-MM-dd</c> and contains no
    /// '|', so no (day, usd) pair can be confused with another.
    /// </summary>
    private static string ComputeHmac(byte[] key, string day, string usdText)
    {
        byte[] message = Encoding.UTF8.GetBytes(day + "|" + usdText);
        byte[] mac = HMACSHA256.HashData(key, message);
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    /// <summary>Constant-time comparison of two hex strings (avoids leaking match position via timing).</summary>
    private static bool FixedTimeEquals(string a, string b)
    {
        byte[] ab = Encoding.ASCII.GetBytes(a);
        byte[] bb = Encoding.ASCII.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ab, bb);
    }
}

/// <summary>
/// Thrown when the <c>spend</c> ledger row for a day fails its HMAC check (the running total was
/// rewritten out-of-band) or is otherwise unparseable. The limiter fails closed on this — a tampered
/// total denies further spend rather than trusting an attacker-supplied number.
/// </summary>
public sealed class SpendLedgerTamperedException : Exception
{
    /// <summary>The UTC <c>yyyy-MM-dd</c> day whose ledger row failed verification.</summary>
    public string Day { get; }

    public SpendLedgerTamperedException(string day)
        : base($"Spend ledger row for day '{day}' failed HMAC verification (tampered or corrupted).")
    {
        Day = day;
    }
}
