using LMP.Core.Data;

namespace LMP.Core.Library;

internal sealed record RadioStyleUsage(string Codes, string? Label, long Stations, long LastUsed);

/// <summary>Verified station participation; legacy style-click aggregates are never read or overwritten.</summary>
internal sealed class RadioStyleHistory(ISqliteConnectionFactory factory)
{
    internal event Action<RadioOwnerContext>? Changed;

    // The tracker calls this on its background writer, only after persisting the qualifying play.
    internal async Task RecordListeningAsync(RadioStyleSelection selection, long endedAtUnixMs,
        Func<bool> ownerIsCurrent, CancellationToken ct = default)
    {
        var ledger = selection.Ledger;
        await ledger.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        bool changed = false;
        try
        {
            if (!ownerIsCurrent()) return;
            var fresh = selection.Entries.Where(entry => !ledger.Counted.Contains(entry.Codes)).ToArray();
            if (fresh.Length == 0) return;
            await using var db = await factory.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var transaction = db.BeginTransaction();
            foreach (var (codes, label) in fresh)
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT INTO RadioStyleListening (OwnerId, Codes, Label, Stations, LastUsed)
                    VALUES ($owner, $codes, $label, 1, $time)
                    ON CONFLICT(OwnerId, Codes) DO UPDATE SET
                        Stations = Stations + 1, LastUsed = MAX(LastUsed, excluded.LastUsed),
                        Label = COALESCE(excluded.Label, Label)
                    """;
                cmd.Parameters.AddWithValue("$owner", ledger.Scope.OwnerId);
                cmd.Parameters.AddWithValue("$codes", codes);
                cmd.Parameters.AddWithValue("$label", (object?)label ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$time", endedAtUnixMs);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            if (!ownerIsCurrent() || ct.IsCancellationRequested) return;
            transaction.Commit();
            foreach (var (codes, _) in fresh) ledger.Counted.Add(codes);
            changed = true;
        }
        finally { ledger.WriteGate.Release(); }

        if (changed) Changed?.Invoke(ledger.Owner);
    }

    internal Task<RadioStyleUsage[]> ReadAsync(RadioOwnerContext owner) => Task.Run(async () =>
    {
        await using var db = await factory.OpenConnectionAsync().ConfigureAwait(false);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Codes, Label, Stations, LastUsed FROM RadioStyleListening
            WHERE OwnerId = $owner ORDER BY Stations DESC, LastUsed DESC, Codes
            """;
        cmd.Parameters.AddWithValue("$owner", owner.ProfileId ?? "guest");
        using var rows = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        List<RadioStyleUsage> result = [];
        while (await rows.ReadAsync().ConfigureAwait(false))
            result.Add(new(rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3)));
        return result.ToArray();
    });
}
