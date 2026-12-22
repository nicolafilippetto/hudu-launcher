using Launcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Launcher.Server.Inventory;

/// <summary>
/// Avviso su un cliente: un flag messo in Hudu (es. "Critical: intervento in corso, sentire il referente").
/// Se il suo tipo è tra quelli scelti dagli admin, prima di collegarsi va confermato di averlo letto.
/// </summary>
public sealed record CompanyAlert(int FlagId, string TypeName, string? Color, string? Description, DateTimeOffset? CreatedAt, bool RequiresConfirmation);

public static class CompanyAlerts
{
    /// <summary>Lunghezza massima della descrizione mostrata (quella di Hudu può essere lunga o in HTML).</summary>
    public const int MaxDescription = 500;

    /// <summary>Avvisi dei clienti indicati: prima quelli da confermare, poi i più recenti.</summary>
    public static async Task<IReadOnlyDictionary<int, IReadOnlyList<CompanyAlert>>> LoadAsync(
        AppDbContext db, IReadOnlyCollection<int> companyIds, IReadOnlySet<int> confirmTypes, CancellationToken ct)
    {
        if (companyIds.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<CompanyAlert>>();
        }

        var flags = await db.CompanyFlags.AsNoTracking().Where(f => companyIds.Contains(f.CompanyId)).ToListAsync(ct);
        if (flags.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<CompanyAlert>>();
        }

        var typeIds = flags.Select(f => f.FlagTypeId).Distinct().ToList();
        var types = await db.FlagTypes.AsNoTracking().Where(t => typeIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
        return flags
            .GroupBy(f => f.CompanyId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<CompanyAlert>)g
                    .Select(f => new CompanyAlert(
                        f.Id,
                        types.TryGetValue(f.FlagTypeId, out var type) ? type.Name : "Flag",
                        types.TryGetValue(f.FlagTypeId, out var colored) ? colored.Color : null,
                        PlainText(f.Description),
                        f.CreatedAt,
                        confirmTypes.Contains(f.FlagTypeId)))
                    .OrderByDescending(a => a.RequiresConfirmation)
                    .ThenByDescending(a => a.CreatedAt)
                    .ToList());
    }

    /// <summary>Avvisi che vanno confermati prima di collegarsi.</summary>
    public static IReadOnlyList<CompanyAlert> ToConfirm(IReadOnlyList<CompanyAlert> alerts) =>
        alerts.Where(a => a.RequiresConfirmation).ToList();

    /// <summary>
    /// Vero se l'utente ha confermato tutti gli avvisi da confermare. Si confermano i flag uno per uno:
    /// un flag nuovo, comparso dopo che la pagina è stata aperta, chiede una nuova conferma.
    /// </summary>
    public static bool Confirmed(IReadOnlyList<CompanyAlert> alerts, IReadOnlyCollection<int>? confirmed) =>
        alerts.Where(a => a.RequiresConfirmation).All(a => confirmed?.Contains(a.FlagId) == true);

    /// <summary>Testo semplice della descrizione: senza tag HTML, spazi compattati, lunghezza limitata.</summary>
    public static string? PlainText(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        // Fine di paragrafi, righe e celle: uno spazio; i tag dentro il testo (grassetto, link…) spariscono.
        var options = System.Text.RegularExpressions.RegexOptions.IgnoreCase;
        var timeout = TimeSpan.FromMilliseconds(200);
        var text = System.Text.RegularExpressions.Regex.Replace(description, @"<\s*/?\s*(p|div|br|li|tr|td|th|h[1-6]|ul|ol|table)\b[^>]*>", " ", options, timeout);
        text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", "", options, timeout);
        text = System.Net.WebUtility.HtmlDecode(text);
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            return null;
        }

        return text.Length <= MaxDescription ? text : text[..MaxDescription].TrimEnd() + "…";
    }
}
