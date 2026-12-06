using Microsoft.EntityFrameworkCore;
using TODOLISTAPI.Models;
using Task = System.Threading.Tasks.Task;

namespace TODOLISTAPI.Services;

// ============================================================
// LIVE "registered account" RESOLVER
//
// GroupMembers.UserId and PersonalContacts.ContactUserId were
// written when the row was CREATED. A person who registered in the
// app LATER keeps a null link forever, and every screen then shows
// them as "External" even though the Users table has their account
// (e.g. a member added by phone number today, who signs up tomorrow).
//
// These helpers re-resolve the link LIVE by phone number — the same
// canonical matching the contact-request flow uses, so Pakistani
// 03xx / +92 / 0092 / spaced forms all match — and the callers
// back-fill the stale row so the fix survives even without repeats.
//
// Safety rules:
//   * only ACTIVE accounts match;
//   * a phone that matches MORE than one active account is treated
//     as ambiguous and never links (same rule as the contact flow).
// ============================================================
public static class RegisteredUserResolver
{
    /// <summary>
    /// Canonical phone -> UserId, for every phone in the input that
    /// matches exactly ONE active account.
    /// </summary>
    public static async Task<Dictionary<string, int>> PhoneToUserIdMapAsync(
        TodoSmartAlertsContext db,
        IEnumerable<string?> phones,
        CancellationToken cancellationToken = default)
    {
        var canonicals = phones
            .Select(TaskRecipientDirectory.NormalizePhone)
            .Where(p => p.Length >= 7)
            .Distinct()
            .ToList();

        if (canonicals.Count == 0)
        {
            return new Dictionary<string, int>();
        }

        // Map every accepted formatting variant back to its canonical
        // form so the SQL filter can use a plain Contains.
        var variantToCanonical = new Dictionary<string, string>();
        foreach (var canonical in canonicals)
        {
            foreach (var variant in TaskRecipientDirectory.PhoneVariants(canonical))
            {
                variantToCanonical[variant] = canonical;
            }
        }

        var variants = variantToCanonical.Keys.ToList();

        var rows = await db.Users.AsNoTracking()
            .Where(u =>
                u.IsActive == true &&
                u.PhoneNumber != null &&
                variants.Contains(
                    u.PhoneNumber.Replace(" ", "").Replace("+", "").Replace("-", "")
                        .Replace("(", "").Replace(")", "").Replace(".", "")
                        .Replace("\u00a0", "").Replace("\t", "").Replace("\r", "").Replace("\n", "")))
            .Select(u => new { u.Id, u.PhoneNumber })
            .ToListAsync(cancellationToken);

        var matches = new Dictionary<string, List<int>>();
        foreach (var row in rows)
        {
            var cleaned = (row.PhoneNumber ?? string.Empty)
                .Replace(" ", "").Replace("+", "").Replace("-", "")
                .Replace("(", "").Replace(")", "").Replace(".", "")
                .Replace("\u00a0", "").Replace("\t", "").Replace("\r", "").Replace("\n", "");

            if (!variantToCanonical.TryGetValue(cleaned, out var canonical))
            {
                continue;
            }

            // Belt and braces: the cleaned value must canonicalize the
            // same way as the saved contact phone.
            if (TaskRecipientDirectory.NormalizePhone(row.PhoneNumber) != canonical)
            {
                continue;
            }

            if (!matches.TryGetValue(canonical, out var list))
            {
                matches[canonical] = list = new List<int>();
            }

            list.Add(row.Id);
        }

        // Unique matches only — two active accounts sharing a number
        // means we cannot pick one safely.
        var result = new Dictionary<string, int>();
        foreach (var pair in matches)
        {
            if (pair.Value.Distinct().Count() == 1)
            {
                result[pair.Key] = pair.Value[0];
            }
        }

        return result;
    }

    /// <summary>
    /// Resolve ONE phone to its active account, or null when the phone
    /// is unknown / belongs to no one / is ambiguous.
    /// </summary>
    public static async Task<int?> ResolveUserIdAsync(
        TodoSmartAlertsContext db,
        string? phone,
        CancellationToken cancellationToken = default)
    {
        var map = await PhoneToUserIdMapAsync(db, new[] { phone }, cancellationToken);
        var canonical = TaskRecipientDirectory.NormalizePhone(phone);

        return canonical.Length > 0 && map.TryGetValue(canonical, out var userId)
            ? userId
            : null;
    }

    // ============================================================
    // SELF-HEALING back-fills (best effort — a failure here must
    // never break the read that triggered it).
    // ============================================================

    /// <summary>
    /// Link stale GroupMember rows to the accounts their phone numbers
    /// now belong to (GroupMembers.UserId stays null forever otherwise).
    /// </summary>
    public static async Task TryLinkGroupMembersAsync(
        TodoSmartAlertsContext db,
        IEnumerable<(int RowId, int UserId)> links,
        CancellationToken cancellationToken = default)
    {
        var list = links.Distinct().ToList();
        if (list.Count == 0)
        {
            return;
        }

        try
        {
            var rowIds = list.Select(l => l.RowId).ToList();
            var tracked = await db.GroupMembers
                .Where(m => rowIds.Contains(m.Id) && m.UserId == null)
                .ToListAsync(cancellationToken);

            foreach (var link in list)
            {
                var row = tracked.FirstOrDefault(m => m.Id == link.RowId);
                if (row != null)
                {
                    row.UserId = link.UserId;
                }
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Read-only fallback: the response already reports the live status.
        }
    }

    /// <summary>
    /// Link stale PersonalContact rows the same way
    /// (PersonalContacts.ContactUserId).
    /// </summary>
    public static async Task TryLinkContactsAsync(
        TodoSmartAlertsContext db,
        IEnumerable<(int RowId, int UserId)> links,
        CancellationToken cancellationToken = default)
    {
        var list = links.Distinct().ToList();
        if (list.Count == 0)
        {
            return;
        }

        try
        {
            var rowIds = list.Select(l => l.RowId).ToList();
            var tracked = await db.PersonalContacts
                .Where(c => rowIds.Contains(c.Id) && c.ContactUserId == null)
                .ToListAsync(cancellationToken);

            foreach (var link in list)
            {
                var row = tracked.FirstOrDefault(c => c.Id == link.RowId);
                if (row != null)
                {
                    row.ContactUserId = link.UserId;
                }
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Read-only fallback.
        }
    }
}
