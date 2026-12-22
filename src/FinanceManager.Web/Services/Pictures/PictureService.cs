using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Services.Pictures;

/// <param name="Redrawing">Another one was asked for.</param>
public sealed record PictureRef(string Url, bool Redrawing);

/// <summary>Which picture shows what, all in memory: lists look up one per row.</summary>
public sealed class PictureBook(IReadOnlyDictionary<(PictureKind Kind, string Subject), PictureRef> pictures,
    IReadOnlyDictionary<(string Purpose, string Counterparty), string> motifs)
{
    public static readonly PictureBook Empty = new(new Dictionary<(PictureKind, string), PictureRef>(), new Dictionary<(string, string), string>());

    public PictureRef? Find(PictureKind kind, string subject) => pictures.GetValueOrDefault((kind, PictureService.Subject(subject)));

    /// <summary>What the booking shows: the picture of its motif, else its company's. Persons have none of their own.</summary>
    public (PictureKind Kind, string Subject)? For(Transaction t) => For(t.DisplayPurpose, t.Counterparty?.Name, t.Counterparty?.IsPerson ?? false);

    public (PictureKind Kind, string Subject)? For(RecurringPayment p) => For(p.Title, p.Recognised ? p.Label : null, false);

    private (PictureKind Kind, string Subject)? For(string? purpose, string? counterparty, bool isPerson)
    {
        if (purpose is not null && motifs.TryGetValue((PictureService.Subject(purpose), PictureService.Subject(counterparty ?? "")), out var motif)
            && Find(PictureKind.Motif, motif) is not null) return (PictureKind.Motif, motif);
        return counterparty is not null && !isPerson && Find(PictureKind.Counterparty, counterparty) is not null ? (PictureKind.Counterparty, counterparty) : null;
    }
}

/// <summary>The pictures as the pages show them, and the user's wish for another one.</summary>
public sealed class PictureService(IDbContextFactory<AppDbContext> dbFactory, IPictureModel model, IOptions<ClaudeOptions> claude,
    IOptions<Banking.SyncOptions> sync)
{
    /// <summary>One reading after the other: the last to read is the last to write <see cref="Book"/>.</summary>
    private readonly SemaphoreSlim _reload = new(1, 1);

    private volatile PictureBook _book = PictureBook.Empty;

    /// <summary>Whether <see cref="PictureWorker"/> draws at all; otherwise nobody would serve a wish.</summary>
    public bool CanDraw => model.IsConfigured && claude.Value.PicturesPerDay > 0 && sync.Value.Enabled;

    /// <summary>As of the last <see cref="ReloadAsync"/>.</summary>
    public PictureBook Book => _book;

    /// <summary>Raised when <see cref="Book"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Raised when the user asked for another picture.</summary>
    public event Action? RedrawRequested;

    /// <summary>How a name is stored and compared.</summary>
    public static string Subject(string name) => name.Trim().ToLowerInvariant();

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _reload.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var pictures = await db.Pictures.AsNoTracking().Where(p => p.Svg != null)
                .Select(p => new { p.Id, p.Kind, p.Subject, p.Version, p.Redraw }).ToListAsync(ct);
            var motifs = await db.PurposeMotifs.AsNoTracking().Where(m => m.Motif != "").ToListAsync(ct);
            _book = new PictureBook(pictures.ToDictionary(p => (p.Kind, p.Subject), p => new PictureRef($"/pictures/{p.Id}/{p.Version}", p.Redraw)),
                motifs.ToDictionary(m => (m.Purpose, m.Counterparty), m => m.Motif));
        }
        finally
        {
            _reload.Release();
        }
        Changed?.Invoke();
    }

    /// <summary>Another drawing, ahead of all that wait; the present one is shown until then.</summary>
    public async Task RedrawAsync(PictureKind kind, string name, CancellationToken ct = default)
    {
        var subject = Subject(name);
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            await db.Pictures.Where(p => p.Kind == kind && p.Subject == subject)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Redraw, true).SetProperty(p => p.Attempts, 0), ct);
        await ReloadAsync(ct);
        RedrawRequested?.Invoke();
    }
}

public static class PictureEndpoints
{
    public static void MapPictures(IEndpointRouteBuilder app) =>
        app.MapGet("/pictures/{id:int}/{version:int}", async (int id, int version, IDbContextFactory<AppDbContext> dbFactory, HttpContext http, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var picture = await db.Pictures.AsNoTracking().Where(p => p.Id == id && p.Svg != null).Select(p => new { p.Svg, p.Version }).SingleOrDefaultAsync(ct);
            if (picture is null) return Results.NotFound();
            // Each drawing has its own address. One drawn anew meanwhile is served at the old one, but not kept there.
            http.Response.Headers.CacheControl = picture.Version == version ? "private, max-age=31536000, immutable" : "no-store";
            // On top of the sanitising, should someone open it as a page.
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Text(picture.Svg!, "image/svg+xml");
        });
}
