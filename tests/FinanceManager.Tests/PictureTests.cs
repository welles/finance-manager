using System.Net;
using FinanceManager.Web.Components.Pictures;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using FinanceManager.Web.Services.Pictures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class FakePictureModel : IPictureModel
{
    public bool IsConfigured { get; set; } = true;
    public Dictionary<string, string> Motifs { get; } = [];
    public List<IReadOnlyList<MotifItem>> Asked { get; } = [];
    public List<IReadOnlyList<string>> Known { get; } = [];
    public List<DrawingRequest> Drawn { get; } = [];
    public HashSet<string> Unusable { get; } = [];
    public HashSet<string> Unanswerable { get; } = [];
    public HashSet<string> LeftOut { get; } = [];
    public Exception? FailWith { get; set; }

    public Task<IReadOnlyDictionary<int, string>> FindMotifsAsync(IReadOnlyList<string> known, IReadOnlyList<MotifItem> items, CancellationToken ct)
    {
        Known.Add(known);
        Asked.Add(items);
        if (FailWith is { } e) throw e;
        if (items.Any(i => Unanswerable.Contains(i.Purpose))) throw new ClassifierAnswerException("declined");
        return Task.FromResult<IReadOnlyDictionary<int, string>>(items.Where(i => !LeftOut.Contains(i.Purpose)).ToDictionary(i => i.Id, i => Motifs.GetValueOrDefault(i.Purpose, "")));
    }

    public Task<string> DrawAsync(DrawingRequest request, CancellationToken ct)
    {
        if (FailWith is { } e) throw e;
        Drawn.Add(request);
        return Task.FromResult(Unusable.Contains(request.Name) ? "<svg onload='x()'/>" : IconSvgTests.Small);
    }
}

public sealed class PictureTests : IAsyncDisposable
{
    private readonly FakePictureModel _model = new();
    private readonly TestServer _server;
    private Account? _giro;
    private int _n;

    public PictureTests() => _server = Server(null);

    private TestServer Server(IReadOnlyDictionary<string, string>? settings) =>
        new(services: s => s.Replace(ServiceDescriptor.Singleton<IPictureModel>(_model)), settings: settings);

    private PicturePainter Painter => _server.Get<PicturePainter>();
    private PictureBook Book => _server.Get<PictureService>().Book;

    [Fact]
    public async Task Categories_come_first_then_companies_then_motifs_and_persons_get_none()
    {
        await OnlyCategories("Mobilität");
        _model.Motifs["ICE Berlin"] = _model.Motifs["ICE Hamburg"] = "Zugticket";
        await Add("Deutsche Bahn", "ICE Berlin", category: "Mobilität");
        await Add("Deutsche Bahn", "ICE Hamburg", category: "Mobilität");
        await Add("Rewe", "Einkauf");
        var pizza = await Add("Erika Muster", "Pizza", person: true);
        await Add("Pocket", "Umbuchung", transfer: true);

        Assert.Equal(4, await Painter.RunAsync());

        Assert.Equal([(PictureKind.Category, "Mobilität"), (PictureKind.Counterparty, "Deutsche Bahn"), (PictureKind.Counterparty, "Rewe"), (PictureKind.Motif, "Zugticket")],
            _model.Drawn.Select(d => (d.Kind, d.Name)));
        Assert.Equal("Mobilität", _model.Drawn[1].Hint);
        Assert.Null(Book.For(await Get(pizza)));
        Assert.Equal(0, await Painter.RunAsync()); // all there, nothing asked again
        Assert.Single(_model.Asked);
    }

    [Fact]
    public async Task A_booking_shows_its_motif_else_its_company_and_a_recurring_payment_too()
    {
        _model.Motifs["Claude-Abo"] = "KI-Assistent";
        var sub = await Add("Anthropic", "Claude-Abo");
        var other = await Add("Anthropic", "Guthaben");
        var unnamed = await Add("Anthropic", null);
        await Painter.RunAsync();

        Assert.Equal((PictureKind.Motif, "KI-Assistent"), Book.For(await Get(sub)));
        Assert.Equal((PictureKind.Counterparty, "Anthropic"), Book.For(await Get(other)));
        Assert.Equal((PictureKind.Counterparty, "Anthropic"), Book.For(await Get(unnamed)));
        var payment = new RecurringPayment("Anthropic", null, Interval.Monthly, 18, default, default, 3, null, Title: "Claude-Abo", Recognised: true);
        Assert.Equal((PictureKind.Motif, "KI-Assistent"), Book.For(payment));
        Assert.Equal((PictureKind.Counterparty, "Anthropic"), Book.For(payment with { Title = null }));

        var html = await Page("/transactions");
        Assert.Contains($"src=\"{Book.Find(PictureKind.Motif, "KI-Assistent")!.Url}\"", html);
        Assert.Contains("fm-badge", html);
    }

    [Fact]
    public async Task The_picture_is_served_to_be_kept_and_harmless()
    {
        await Painter.RunAsync();
        var client = _server.CreateClient();
        var url = Book.Find(PictureKind.Category, "Wohnen")!.Url;

        var response = await client.GetAsync(url);

        Assert.Equal("image/svg+xml", response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("immutable", response.Headers.CacheControl!.ToString());
        Assert.Contains("sandbox", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(IconSvgTests.Small, await response.Content.ReadAsStringAsync());
        Assert.True((await client.GetAsync(url[..url.LastIndexOf('/')] + "/99")).Headers.CacheControl!.NoStore);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/pictures/9999/1")).StatusCode);
        Assert.Contains($"src=\"{url}\"", await Page("/settings"));
    }

    [Fact]
    public async Task Drawn_anew_on_request_ahead_of_the_rest_and_the_old_one_stays_until_then()
    {
        await OnlyCategories("Wohnen");
        await Painter.RunAsync();
        var old = Book.Find(PictureKind.Category, "Wohnen")!;
        await Add("Rewe", null);

        await _server.Get<PictureService>().RedrawAsync(PictureKind.Category, "Wohnen");
        Assert.Equal(old with { Redrawing = true }, Book.Find(PictureKind.Category, "Wohnen"));
        await Painter.RunAsync();

        Assert.Equal([("Wohnen", false), ("Wohnen", true), ("Rewe", false)], _model.Drawn.Select(d => (d.Name, d.Again)));
        var now = Book.Find(PictureKind.Category, "Wohnen")!;
        Assert.NotEqual(old.Url, now.Url);
        Assert.False(now.Redrawing);
    }

    [Fact]
    public async Task A_renamed_category_gets_another_and_its_old_name_the_old_one_again()
    {
        await OnlyCategories("Wohnen");
        await Painter.RunAsync();
        var category = Assert.Single(await _server.Get<CategoryService>().GetCategoriesAsync());

        await _server.Get<CategoryService>().SaveCategoryAsync(category.Id, "Haustiere", null);
        await Painter.RunAsync();
        await _server.Get<CategoryService>().SaveCategoryAsync(category.Id, "Wohnen", null);
        await Painter.RunAsync();

        Assert.Equal(["Wohnen", "Haustiere"], _model.Drawn.Select(d => d.Name));
    }

    [Fact]
    public async Task No_more_than_the_daily_number_also_after_a_restart()
    {
        await using var server = Server(new Dictionary<string, string> { ["Anthropic:PicturesPerDay"] = "3" });
        Assert.Equal(3, await server.Get<PicturePainter>().RunAsync());
        // The count is in the database, not in the painter.
        var restarted = ActivatorUtilities.CreateInstance<PicturePainter>(server.Services);
        Assert.Equal(0, await restarted.RunAsync());

        server.Time.Advance(TimeSpan.FromDays(1));

        Assert.Equal(3, await restarted.RunAsync());
    }

    [Fact]
    public async Task A_failed_drawing_waits_longer_each_time_and_is_given_up()
    {
        await OnlyCategories("Wohnen");
        _model.Unusable.Add("Wohnen");

        Assert.Equal(0, await Painter.RunAsync());
        await Painter.RunAsync();
        Assert.Single(_model.Drawn);
        foreach (var hours in new[] { 1, 2, 4 })
        {
            _server.Time.Advance(TimeSpan.FromHours(hours) - TimeSpan.FromMinutes(1));
            var before = _model.Drawn.Count;
            await Painter.RunAsync();
            Assert.Equal(before, _model.Drawn.Count);
            _server.Time.Advance(TimeSpan.FromMinutes(1));
            await Painter.RunAsync();
            Assert.Equal(before + 1, _model.Drawn.Count);
        }
        _server.Time.Advance(PicturePainter.GiveUpFor - TimeSpan.FromMinutes(1));
        await Painter.RunAsync();

        Assert.Equal(PicturePainter.MaxAttempts, _model.Drawn.Count);
        Assert.Null(Book.Find(PictureKind.Category, "Wohnen"));

        // Weeks later once more.
        _model.Unusable.Clear();
        _server.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await Painter.RunAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unreachable_Claude_costs_no_attempt_and_no_drawing_of_the_day(bool timeout)
    {
        await OnlyCategories("Wohnen");
        _model.FailWith = timeout ? new TaskCanceledException("timeout") : new HttpRequestException("down");
        await Painter.RunAsync();
        _model.FailWith = null;
        Assert.Equal(0, await Painter.RunAsync()); // pauses

        await using (var db = _server.Db())
        {
            Assert.Empty(await db.Pictures.ToListAsync());
            Assert.EndsWith(" 0", (await db.Settings.SingleAsync(s => s.Key == PicturePainter.DrawnKey)).Value);
        }
        _server.Time.Advance(PicturePainter.RetryAfter);
        Assert.Equal(1, await Painter.RunAsync());
    }

    [Fact]
    public async Task A_purpose_without_an_answer_does_not_keep_the_others_from_theirs()
    {
        _model.Unanswerable.Add("Böse");
        _model.Motifs["Miete Januar"] = "Miete";
        await Add("Vermieter", "Miete Januar");
        await Add("Vermieter", "Böse");
        var third = await Add("Vermieter", "Kaution");

        await Painter.RunAsync();
        var asked = _model.Asked.Count;
        await Painter.RunAsync();

        Assert.Equal(asked, _model.Asked.Count);
        Assert.NotNull(Book.Find(PictureKind.Motif, "Miete"));
        // What is there is offered for the next ones.
        _model.Motifs["Miete Februar"] = "miete";
        var later = await Add("Vermieter", "Miete Februar");
        await Painter.RunAsync();
        Assert.Equal(["Miete"], _model.Known[^1]);
        Assert.Equal(PictureKind.Motif, Book.For(await Get(later))!.Value.Kind);
        Assert.Equal(PictureKind.Counterparty, Book.For(await Get(third))!.Value.Kind);
        Assert.Single(_model.Drawn, d => d.Kind == PictureKind.Motif);
    }

    [Fact]
    public async Task Bookings_before_the_start_date_are_not_drawn_and_without_a_key_nothing_is()
    {
        await OnlyCategories("Wohnen");
        await Add("Alt", "Alt", date: "2026-01-01");
        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 6, 1));
        await Painter.RunAsync();
        Assert.Equal(["Wohnen"], _model.Drawn.Select(d => d.Name));
        Assert.Empty(_model.Asked);

        _model.IsConfigured = false;
        await Add("Neu", "Neu");
        Assert.Equal(0, await Painter.RunAsync());
        Assert.DoesNotContain("neu zeichnen", await Page("/settings"));
    }

    [Fact]
    public async Task Motifs_nobody_answers_for_wait_longer_each_time_and_do_not_hold_up_the_drawings()
    {
        await OnlyCategories("Wohnen");
        foreach (var i in Enumerable.Range(0, 8))
        {
            _model.Unanswerable.Add($"Zweck {i}");
            await Add("Rewe", $"Zweck {i}");
        }
        Assert.Equal(2, await Painter.RunAsync());
        var once = _model.Asked.Count;

        await Painter.RunAsync();
        Assert.Equal(once, _model.Asked.Count);
        _server.Time.Advance(PicturePainter.RetryAfter);
        await Painter.RunAsync();
        Assert.Equal(2 * once, _model.Asked.Count);
        _server.Time.Advance(PicturePainter.RetryAfter);
        await Painter.RunAsync();
        Assert.Equal(2 * once, _model.Asked.Count);

        _model.Unanswerable.Clear();
        _server.Time.Advance(PicturePainter.RetryAfter);
        await Painter.RunAsync();
        Assert.Equal(2 * once + 1, _model.Asked.Count);
    }

    [Fact]
    public async Task A_single_purpose_without_an_answer_is_asked_again_later()
    {
        await OnlyCategories("Wohnen");
        _model.Motifs["ICE"] = "Zugticket";
        _model.Unanswerable.Add("ICE");
        var id = await Add("Bahn", "ICE");
        await Painter.RunAsync();
        await Painter.RunAsync();
        Assert.Single(_model.Asked);

        _model.Unanswerable.Clear();
        _server.Time.Advance(PicturePainter.RetryAfter);
        await Painter.RunAsync();

        Assert.Equal((PictureKind.Motif, "Zugticket"), Book.For(await Get(id)));
    }

    [Fact]
    public async Task The_newest_purposes_without_an_answer_do_not_hold_up_the_older_ones_for_good()
    {
        await OnlyCategories("Wohnen");
        foreach (var i in Enumerable.Range(1, 8))
        {
            if (i > 5) _model.Unanswerable.Add($"Zweck {i}");
            else _model.Motifs[$"Zweck {i}"] = $"Motiv {i}";
            await Add("Rewe", $"Zweck {i}", date: $"2026-06-0{i}");
        }
        await Painter.RunAsync();
        Assert.Null(Book.Find(PictureKind.Motif, "Motiv 1"));

        _server.Time.Advance(PicturePainter.RetryAfter);
        await Painter.RunAsync();
        var asked = _model.Asked.Count;
        await Painter.RunAsync();

        Assert.All(Enumerable.Range(1, 5), i => Assert.NotNull(Book.Find(PictureKind.Motif, $"Motiv {i}")));
        Assert.Equal(asked, _model.Asked.Count); // the others are settled
    }

    [Fact]
    public async Task A_purpose_the_answer_leaves_out_is_asked_once_more_and_then_settled()
    {
        _model.Motifs["Miete"] = "Miete";
        _model.LeftOut.Add("Kaution");
        await Add("Vermieter", "Miete");
        await Add("Vermieter", "Kaution");

        await Painter.RunAsync();
        await Painter.RunAsync();

        Assert.Equal([2, 1], _model.Asked.Select(a => a.Count));
        Assert.NotNull(Book.Find(PictureKind.Motif, "Miete"));
    }

    [Fact]
    public async Task A_booking_without_a_recognised_counterparty_gets_its_motif_and_does_not_stop_the_rest()
    {
        await OnlyCategories("Wohnen");
        _model.Motifs["Miete Januar"] = "Miete";
        var id = await Add(null, "Miete Januar");
        await Add(null, null);

        Assert.Equal(2, await Painter.RunAsync());

        Assert.Equal((PictureKind.Motif, "Miete"), Book.For(await Get(id)));
    }

    [Fact]
    public async Task A_wish_is_served_also_when_no_booking_shows_the_picture_any_more()
    {
        await OnlyCategories("Wohnen");
        var id = await Add("Rewe", null);
        await Painter.RunAsync();
        await using (var db = _server.Db()) await db.Transactions.Where(t => t.Id == id).ExecuteDeleteAsync();

        await _server.Get<PictureService>().RedrawAsync(PictureKind.Counterparty, "Rewe");
        await Painter.RunAsync();

        Assert.False(Book.Find(PictureKind.Counterparty, "Rewe")!.Redrawing);
    }

    [Theory]
    [InlineData("true", "50", true)]
    [InlineData("true", "0", false)]
    [InlineData("false", "50", false)]
    public async Task Another_drawing_is_offered_only_where_one_will_come(string sync, string perDay, bool offered)
    {
        await using var server = Server(new Dictionary<string, string> { ["FinanceManager:Sync:Enabled"] = sync, ["Anthropic:PicturesPerDay"] = perDay });
        await using (var db = server.Db())
        {
            db.Pictures.Add(new Picture { Kind = PictureKind.Category, Subject = "wohnen", Svg = IconSvgTests.Small, Version = 1 });
            await db.SaveChangesAsync();
        }
        await server.Get<PictureService>().ReloadAsync();

        var html = WebUtility.HtmlDecode(await server.CreateClient().GetStringAsync("/settings"));

        Assert.Equal(offered, html.Contains("Piktogramm neu zeichnen"));
    }

    [Fact]
    public void Claude_is_told_neither_ibans_nor_names_of_persons()
    {
        var motifs = ClaudePictureModel.MotifPrompt(["Miete"], [new(1, "Miete DE89 3704 0044 0532 0130 00", "Erika Muster", true), new(2, "ICE", "Deutsche Bahn", false)]);
        Assert.DoesNotContain("0532", motifs);
        Assert.DoesNotContain("Erika", motifs);
        Assert.Contains("Deutsche Bahn", motifs);
        Assert.Equal("""{"art":"Firma","name":"Müller","dazu":"Shopping","neu":true}""", ClaudePictureModel.DrawingPrompt(new(PictureKind.Counterparty, "Müller", "Shopping", true)));
    }

    [Theory]
    [InlineData("Erika Muster", "EM")]
    [InlineData("Dr. Max von Beispiel", "DB")]
    [InlineData("erika", "E")]
    [InlineData("123", "")]
    public void Initials_of_persons(string name, string expected) => Assert.Equal(expected, CounterpartyIcon.Initials(name));

    private async Task<string> Page(string path) => WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync(path));

    private async Task OnlyCategories(string name)
    {
        await using var db = _server.Db();
        await db.Categories.Where(c => c.Name != name).ExecuteDeleteAsync();
    }

    private async Task<Transaction> Get(int id)
    {
        await using var db = _server.Db();
        return await db.Transactions.AsNoTracking().Include(t => t.Counterparty).SingleAsync(t => t.Id == id);
    }

    private async Task<int> Add(string? counterparty, string? purpose, bool person = false, string? category = null, bool transfer = false, string date = "2026-06-10")
    {
        await using var db = _server.Db();
        if (_giro is null)
        {
            _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto" };
            db.Accounts.Add(_giro);
            await db.SaveChangesAsync();
        }
        var t = new Transaction
        {
            AccountId = _giro.Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = -10_00, BookingDate = DateOnly.Parse(date),
            CounterpartyName = counterparty?.ToUpperInvariant(), DisplayPurpose = purpose, NamingDone = true, Status = TransactionStatus.Booked,
            TransferAccountId = transfer ? _giro.Id : null,
            Counterparty = counterparty is null ? null : await db.Counterparties.SingleOrDefaultAsync(c => c.Name == counterparty) ?? new Counterparty { Name = counterparty, IsPerson = person },
            CategoryId = category is null ? null : (await db.Categories.SingleAsync(c => c.Name == category)).Id,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
