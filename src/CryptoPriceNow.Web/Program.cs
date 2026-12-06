using CryptoPriceNow.Data;
using CryptoPriceNow.Data.Services;
using CryptoPriceNow.Services;
using CryptoPriceNow.Web.Models;
using CryptoPriceNow.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<CryptoPriceNow.Web.Support.FxRateService>();
builder.Services.AddSingleton<CryptoPriceNow.Web.Support.MonericaDirectoryService>();

// Registers exchange clients + options binding
builder.Services.AddCryptoPriceNowServices(builder.Configuration);

// Amount-accurate swap quoting for /swap (fans out to each exchange with the real amount).
builder.Services.AddSingleton<CryptoPriceNow.Web.Support.SwapQuoteService>();
builder.Services.AddSingleton<CryptoPriceNow.Web.Support.MillionaireService>();
builder.Services.AddSingleton<CryptoPriceNow.Web.Support.KnownExchangeKeys>();

// Postgres quote store. No-ops (NullPriceQuoteSink) when ConnectionStrings:PriceDb
// is absent, so the site runs unchanged without a database.
builder.Services.AddCryptoPriceNowData(builder.Configuration);

// Override IPriceService to singleton so the cache is shared across ALL requests.
builder.Services.AddSingleton<IPriceService, PriceService>();

// Background warmer — fetches all prices on startup and every N seconds.
builder.Services.AddHostedService<PriceWarmingService>();

// On-chain network/gas fees (BTC/ETH/XMR) — free public sources, no key needed.
builder.Services.Configure<NetworkFeeOptions>(builder.Configuration.GetSection("NetworkFee"));
builder.Services.AddSingleton<INetworkFeeService, NetworkFeeService>();
builder.Services.AddHostedService<NetworkFeeWarmingService>();

// Publishes the public price API (xmr-usdt.json, xmr-btc.json, xmr-eth.json + index.html)
// to Bunny Edge Storage every 30s, so api.moneropricenow.com is served by the CDN and never
// hits this web server. No-op unless Bunny:StorageKey is configured (server-side only).
builder.Services.AddHostedService<BunnyPricePublisher>();

// Publishes swap-rates.json (best rate versus typical rate, per pair and per exchange, last
// 30 days) to the same public API every few hours. SwapRaven reads it.
builder.Services.AddHostedService<SwapRateSummaryPublisher>();

var app = builder.Build();

// ── Database migration on startup ────────────────────────────────────────────
// Applies any pending EF migrations before the site starts serving. New deploys
// with new migrations self-upgrade the schema. Disable with
// Database:MigrateOnStartup=false if you ever want to run migrations manually.
var priceDbConfigured = !string.IsNullOrWhiteSpace(
    builder.Configuration.GetConnectionString("PriceDb"));

if (priceDbConfigured && builder.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    using var scope = app.Services.CreateScope();
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PriceDbContext>>();
    await using var db = await factory.CreateDbContextAsync();
    try
    {
        await db.Database.MigrateAsync();
        app.Logger.LogInformation("[PriceDb] Migrations applied / schema up to date");
    }
    catch (Exception ex)
    {
        // Don't kill the site if Postgres is down — quotes just won't log and
        // the chart will show as unavailable until the DB comes back.
        app.Logger.LogError(ex, "[PriceDb] Migration failed — price logging disabled until DB is reachable");
    }
}

var torUrl = builder.Configuration.GetValue<string>("TorUrl") ?? string.Empty;

// Remove X-Powered-By and other identifying headers
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.Remove("X-Powered-By");
        context.Response.Headers.Remove("X-AspNet-Version");
        context.Response.Headers.Remove("X-AspNetMvc-Version");
        context.Response.Headers.Remove("Server");

        // Advertise .onion version to Tor Browser on clearnet responses only.
        // Tor Browser reads Onion-Location and shows a ".onion available" pill.
        if (!string.IsNullOrEmpty(torUrl) && !context.Request.Host.Host.EndsWith(".onion", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers["Onion-Location"] = torUrl + context.Request.Path + context.Request.QueryString;
        }

        return Task.CompletedTask;
    });
    await next();
});

// Force lowercase URLs: 301-redirect any request whose PATH contains uppercase letters to
// the all-lowercase form (query string preserved verbatim — values like pair=XMR/USDT:Tron
// stay untouched). This keeps a single canonical casing per URL so mixed-case inbound links
// don't spawn duplicate pages. Static assets (paths with a file extension) are skipped.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value;
    if (!string.IsNullOrEmpty(path)
        && !System.IO.Path.HasExtension(path)
        && path.Any(char.IsUpper))
    {
        // Always a single leading slash: "//other-site.example/A" must not become a redirect to another site.
        context.Response.Redirect("/" + path.ToLowerInvariant().TrimStart('/', '\\') + context.Request.QueryString, permanent: true);
        return;
    }

    await next();
});

var disableHttpsRedirect = builder.Configuration.GetValue<bool>("DisableHttpsRedirect");

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    if (!disableHttpsRedirect)
    {
        app.UseHsts();
    }
}

// Render a branded 404 (and other status codes) via the /NotFound page.
app.UseStatusCodePagesWithReExecute("/NotFound");

if (!disableHttpsRedirect)
{
    app.UseHttpsRedirection();
}
app.UseRouting();
app.UseAuthorization();

app.MapStaticAssets();
app.MapRazorPages().WithStaticAssets();

// XML sitemap, generated from the same PairCatalog single-source-of-truth the
// routes use (so a new pair shows up automatically) plus the static info pages.
app.MapGet("/sitemap.xml", async (HttpContext http, CancellationToken ct) =>
{
    const string origin = "https://moneropricenow.com";
    var today = DateTime.UtcNow.ToString("yyyy-MM-dd");

    var entries = new List<(string Loc, string ChangeFreq, string Priority)>();
    // Live price pages — market-driven, so they change constantly.
    foreach (var p in PairCatalog.All)
        entries.Add((origin + p.Url, "hourly", string.IsNullOrEmpty(p.Slug) ? "1.0" : "0.9"));

    // Fixed-rate page for every pair (/fixed, /fixed/xmr-btc, …).
    foreach (var p in PairCatalog.All)
        entries.Add((origin + p.FixedUrl, "hourly", "0.8"));

    // The browsable exchange index and one page per active exchange (slug from its name).
    var directory = http.RequestServices.GetService<CryptoPriceNow.Data.Services.ExchangeDirectoryService>();
    if (directory is not null)
    {
        try
        {
            entries.Add(($"{origin}/exchanges", "daily", "0.8"));
            foreach (var e in await directory.GetActiveAsync(ct))
            {
                var slug = CryptoPriceNow.Data.Services.ExchangeSlug.From(e.SiteName);
                if (!string.IsNullOrEmpty(slug))
                    entries.Add(($"{origin}/exchange/{slug}", "hourly", "0.7"));
            }
        }
        catch { /* DB unavailable — ship the sitemap without exchange pages rather than 500. */ }
    }
    // Stable informational pages.
    foreach (var info in new[]
        {
            ("/millionaire", "0.6"), ("/network", "0.6"), ("/about", "0.5"),
            ("/history", "0.7"), ("/widget", "0.5"),
            ("/sponsors", "0.4"), ("/listing-requirements", "0.4"), ("/contact", "0.4"), ("/privacy", "0.3"),
        })
        entries.Add((origin + info.Item1, "monthly", info.Item2));

    // One converter page per supported currency (/convert/xmr-to-usd …).
    foreach (var fiat in CryptoPriceNow.Web.Support.FiatCatalog.All)
        entries.Add(($"{origin}/convert/xmr-to-{fiat.Slug}", "hourly", "0.8"));

    var sb = new System.Text.StringBuilder();
    sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
    sb.Append("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n");
    foreach (var (loc, changefreq, priority) in entries)
        sb.Append("  <url>\n")
          .Append($"    <loc>{loc}</loc>\n")
          .Append($"    <lastmod>{today}</lastmod>\n")
          .Append($"    <changefreq>{changefreq}</changefreq>\n")
          .Append($"    <priority>{priority}</priority>\n")
          .Append("  </url>\n");
    sb.Append("</urlset>\n");
    return Results.Content(sb.ToString(), "application/xml");
});

// Embeddable price card and badge for other sites (see /widget). Plain HTML and SVG: no script,
// no cookie, nothing about the visitor stored. Cached for a minute.
app.MapGet("/embed/price", async (HttpContext http, CryptoPriceNow.Web.Support.MillionaireService prices, CancellationToken ct) =>
{
    var snap = await prices.GetAsync(ct);
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var price = snap.Price is decimal p ? "$" + p.ToString("N2", inv) : "--";
    var dayAgo = snap.Comparisons.FirstOrDefault(c => c.Days == 1)?.Price;
    var change = snap.Price is decimal now && dayAgo is decimal then && then > 0m ? (now - then) / then * 100m : (decimal?)null;
    var changeText = change is decimal c ? c.ToString("+0.00;-0.00", inv) + "% in 24h" : "";
    var color = change is decimal cc && cc < 0m ? "#ff6b6b" : "#3ddc84";
    http.Response.Headers["Cache-Control"] = "public, max-age=60";
    var html = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta http-equiv=\"refresh\" content=\"60\"><meta name=\"robots\" content=\"noindex\"><title>Monero price</title>"
        + "<style>html,body{margin:0;background:transparent}a{display:block;box-sizing:border-box;width:260px;height:112px;padding:14px 16px;border-radius:12px;background:#15161a;border:1px solid #2a2c33;"
        + "font-family:system-ui,-apple-system,Segoe UI,Roboto,sans-serif;text-decoration:none;color:#f2f2f2}.l{font-size:12px;color:#9aa0aa;letter-spacing:.04em}.p{font-size:30px;font-weight:700;color:#ff7a2f;line-height:1.2;margin:4px 0}"
        + ".c{font-size:12px}.s{font-size:11px;color:#9aa0aa;float:right}</style></head><body>"
        + $"<a href=\"https://moneropricenow.com/\" target=\"_blank\" rel=\"noopener\"><div class=\"l\">MONERO (XMR)</div><div class=\"p\">{price}</div><div class=\"c\"><span style=\"color:{color}\">{changeText}</span><span class=\"s\">moneropricenow.com</span></div></a>"
        + "</body></html>";
    return Results.Content(html, "text/html; charset=utf-8");
});

app.MapGet("/badge/xmr-usd.svg", async (HttpContext http, CryptoPriceNow.Web.Support.MillionaireService prices, CancellationToken ct) =>
{
    var snap = await prices.GetAsync(ct);
    var price = snap.Price is decimal p ? "$" + p.ToString("N2", System.Globalization.CultureInfo.InvariantCulture) : "--";
    http.Response.Headers["Cache-Control"] = "public, max-age=60";
    var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"176\" height=\"28\" role=\"img\" aria-label=\"Monero price " + price + "\">"
        + "<rect width=\"176\" height=\"28\" rx=\"6\" fill=\"#15161a\"/><rect width=\"84\" height=\"28\" rx=\"6\" fill=\"#ff6600\"/><rect x=\"78\" width=\"6\" height=\"28\" fill=\"#ff6600\"/>"
        + "<g font-family=\"Verdana,DejaVu Sans,sans-serif\" font-size=\"12\" font-weight=\"bold\"><text x=\"42\" y=\"18\" text-anchor=\"middle\" fill=\"#111\">XMR price</text>"
        + "<text x=\"130\" y=\"18\" text-anchor=\"middle\" fill=\"#f2f2f2\">" + price + "</text></g></svg>";
    return Results.Content(svg, "image/svg+xml");
});

// Public price endpoints accept ONLY the PairCatalog pairs (served from the warm snapshot).
// Any other base/quote is rejected up front so it can never trigger a live exchange fan-out.
static IResult UnsupportedPair() => Results.BadRequest(new
{
    error = "Unsupported pair.",
    supported = PairCatalog.All.Select(p => new { @base = p.Base, quote = p.ApiQuote }),
});

app.MapGet("/api/prices", async (
    [FromServices] IPriceService prices,
    string @base,
    string quote,
    CancellationToken ct) =>
{
    if (!PriceService.IsSupportedPair(@base, quote)) return UnsupportedPair();

    var results = await prices.GetPricesAsync(@base, quote, ct);
    return Results.Ok(results.Select(r => new
    {
        exchange = r.Exchange,
        pair = $"{r.Base.Ticker}/{r.Quote.Ticker}",
        price = r.Price,
        tsUtc = r.TimestampUtc
    }));
});

app.MapGet("/api/prices/two-way", async (
    [FromServices] IPriceService prices,
    string @base,
    string quote,
    CancellationToken ct) =>
{
    if (!PriceService.IsSupportedPair(@base, quote)) return UnsupportedPair();

    var rows = await prices.GetTwoWayPricesAsync(@base, quote, ct);
    return Results.Ok(rows);
});

// Live amount-accurate swap quotes, streamed one JSON object per line (NDJSON) as each exchange
// responds — the /swap page reads this and renders rows in as they arrive.
app.MapGet("/swap/stream", async (
    HttpContext http,
    [FromServices] CryptoPriceNow.Web.Support.SwapQuoteService swap,
    string? from,
    string? to,
    decimal? amount,
    string? rate,
    CancellationToken ct) =>
{
    http.Response.ContentType = "application/x-ndjson; charset=utf-8";
    http.Response.Headers["Cache-Control"] = "no-store";
    http.Response.Headers["X-Accel-Buffering"] = "no"; // tell nginx not to buffer the stream

    var amt = amount is > 0 and < 1_000_000_000 ? amount.Value : 0m;
    if (amt <= 0)
    {
        return;
    }

    var fixedRate = string.Equals(rate, "fixed", StringComparison.OrdinalIgnoreCase);
    var session = swap.Start(from ?? string.Empty, to ?? string.Empty, amt, fixedRate);
    if (session is null)
    {
        return;
    }

    await foreach (var q in session.ReadAsync(ct))
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            name = q.SiteName,
            receive = q.Receive,
            perXmr = q.PerXmr,
            privacy = q.PrivacyLevel?.ToString(),
            sponsor = q.IsSponsor,
            outHref = q.OutHref,
            exchangeUrl = q.ExchangeUrl,
        });
        await http.Response.WriteAsync(payload + "\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }

    // Too many fresh quote runs this minute: tell the page so it can say "try again in a minute".
    if (session.Busy)
    {
        await http.Response.WriteAsync("{\"busy\":true}\n", ct);
    }
});

// ── Headline XMR price — MOVED to the CDN ────────────────────────────────────
// The public XMR price API is now served entirely from Bunny at
// https://api.moneropricenow.com/xmr-usdt.json (see BunnyPricePublisher), so it never
// hits this web server. The old in-app endpoint /api/price/xmr-usdt.json was removed and
// now returns 404 — external consumers should use api.moneropricenow.com.

// Monero Millionaire (/millionaire): XMR needed for 1,000,000 USDT now and 1/7/30/90 days ago.
app.MapGet("/api/millionaire", async (
    [FromServices] CryptoPriceNow.Web.Support.MillionaireService millionaire,
    HttpContext http,
    CancellationToken ct) =>
{
    http.Response.Headers["Cache-Control"] = "no-store";
    return Results.Ok(await millionaire.GetAsync(ct));
});

// ── Price history (/api/history) ─────────────────────────────────────────────
// Bucketed buy/sell/market averages for the chart. range = one of the presets
// in PriceHistoryService.Presets (30m, 1h, 3h, 6h, 12h, 24h, 3d, 7d).
// Returns { enabled:false } when no database is configured so the front-end
// hides the chart section cleanly.
app.MapGet("/api/history", async (
    HttpContext http,
    string? pair,
    string? range,
    string? rateType,
    string? exchange,
    CancellationToken ct) =>
{
    var history = http.RequestServices.GetService<PriceHistoryService>();
    if (history is null)
        return Results.Ok(new { enabled = false, points = Array.Empty<object>() });

    // Optional rate-type filter: "float" or "fixed". Anything else = all types (legacy chart).
    var rt = rateType?.Trim().ToLowerInvariant();
    if (rt is not ("float" or "fixed")) rt = null;

    // Only allow pairs the warmer actually tracks — prevents arbitrary-string
    // queries against the table. The allow-list is the catalog itself, so any
    // pair added in PairCatalog.All is queryable here automatically.
    var requestedPair = string.IsNullOrWhiteSpace(pair)
        ? PairCatalog.Usdt.HistoryPair
        : pair.Trim();

    var trackedPair = PairCatalog.All
        .FirstOrDefault(p => p.HistoryPair.Equals(requestedPair, StringComparison.OrdinalIgnoreCase));
    if (trackedPair is null)
        return Results.BadRequest(new { error = "unknown pair" });

    // Optional single-exchange filter: /api/history?...&exchange=<key> charts just that
    // exchange (raw quotes binned on the fly) instead of the pooled all-exchange rollup.
    var exchangeKey = string.IsNullOrWhiteSpace(exchange) ? null : exchange.Trim();

    // The per-exchange chart bins raw quotes on every call, so only known exchanges are
    // accepted and each answer is shared for 60 seconds instead of re-running the query.
    if (exchangeKey is not null)
    {
        if (!http.RequestServices.GetRequiredService<CryptoPriceNow.Web.Support.KnownExchangeKeys>().TryGetCanonical(exchangeKey, out var canonicalKey))
            return Results.BadRequest(new { error = "unknown exchange" });
        exchangeKey = canonicalKey;
    }

    try
    {
        CryptoPriceNow.Data.Models.HistoryResult result;
        if (exchangeKey is null)
        {
            result = await history.GetHistoryAsync(trackedPair.HistoryPair, range, rt, ct);
        }
        else
        {
            // Unknown range strings fall back to the default preset, so normalize before keying
            // the cache; otherwise random range values would each get their own entry.
            PriceHistoryService.TryGetPreset(range, out var preset);
            var memo = http.RequestServices.GetRequiredService<IMemoryCache>();
            var cacheKey = $"exhist:{exchangeKey}:{trackedPair.HistoryPair}:{preset.Key}:{rt ?? "all"}";
            if (!memo.TryGetValue(cacheKey, out CryptoPriceNow.Data.Models.HistoryResult? cachedResult) || cachedResult is null)
            {
                cachedResult = await history.GetExchangeHistoryAsync(exchangeKey, trackedPair.HistoryPair, preset.Key, rt, ct);
                memo.Set(cacheKey, cachedResult, TimeSpan.FromSeconds(60));
            }

            result = cachedResult;
        }

        // Which range presets have enough history behind them to be worth showing?
        // A range is available once data spans at least that far back. The shortest
        // preset is always available so there's never an empty range bar.
        var now = DateTimeOffset.UtcNow;
        var span = result.OldestUtc.HasValue ? now - result.OldestUtc.Value : TimeSpan.Zero;
        var presets = PriceHistoryService.Presets;
        var available = presets
            .Where((p, i) => i == 0 || span >= p.Range)
            .Select(p => p.Key)
            .ToArray();

        return Results.Ok(new
        {
            enabled = true,
            pair = result.Pair,
            range = result.RangeKey,
            rateType = rt ?? "all",
            bucketSeconds = result.BucketSeconds,
            oldestMs = result.OldestUtc?.ToUnixTimeMilliseconds(),
            availableRanges = available,
            points = result.Points.Select(p => new
            {
                t = p.BucketUtc.ToUnixTimeMilliseconds(),
                buy = p.AvgBuy,
                sell = p.AvgSell,
                market = p.Market,
                n = p.Samples
            })
        });
    }
    catch (OperationCanceledException) { throw; }
    catch
    {
        // DB temporarily unreachable — degrade gracefully, don't 500 the chart.
        return Results.Ok(new { enabled = false, points = Array.Empty<object>() });
    }
});

// Current network fee for a coin — polled by the live summary block so the
// fee values (and their change direction) update without a page reload.
app.MapGet("/api/network-fee", async (
    HttpContext http,
    string? network,
    CancellationToken ct) =>
{
    var svc = http.RequestServices.GetService<INetworkFeeService>();
    if (svc is null) return Results.Ok(new { ok = false });

    var requested = (network ?? "").Trim().ToLowerInvariant();
    var tracked = PairCatalog.All
        .Select(p => p.FeeNetwork)
        .FirstOrDefault(n => !string.IsNullOrEmpty(n) && n.Equals(requested, StringComparison.OrdinalIgnoreCase));
    if (tracked is null) return Results.BadRequest(new { error = "unknown network" });

    var fee = await svc.GetFeeAsync(tracked, ct);
    if (fee is null) return Results.Ok(new { ok = false });

    return Results.Ok(new
    {
        ok = true,
        network = fee.Network,
        title = fee.Title,
        note = fee.Note,
        updatedAtMs = fee.UpdatedAtUtc.ToUnixTimeMilliseconds(),
        tiers = fee.Tiers.Select(t => new
        {
            label = t.Label,
            primary = t.Primary,
            secondary = t.Secondary,
            usd = t.Usd
        })
    });
});

// Network-fee history (BTC/ETH/XMR) for the per-page fee chart.
app.MapGet("/api/fee-history", async (
    HttpContext http,
    string? network,
    string? range,
    CancellationToken ct) =>
{
    var history = http.RequestServices.GetService<NetworkFeeHistoryService>();
    if (history is null)
        return Results.Ok(new { enabled = false, points = Array.Empty<object>() });

    // Allow-list: only the networks our pages actually track.
    var requested = (network ?? "").Trim().ToLowerInvariant();
    var tracked = PairCatalog.All
        .Select(p => p.FeeNetwork)
        .FirstOrDefault(n => !string.IsNullOrEmpty(n) && n.Equals(requested, StringComparison.OrdinalIgnoreCase));
    if (tracked is null)
        return Results.BadRequest(new { error = "unknown network" });

    try
    {
        var result = await history.GetHistoryAsync(tracked, range, ct);

        var now = DateTimeOffset.UtcNow;
        var span = result.OldestUtc.HasValue ? now - result.OldestUtc.Value : TimeSpan.Zero;
        var presets = NetworkFeeHistoryService.Presets;
        var available = presets
            .Where((p, i) => i == 0 || span >= p.Range)
            .Select(p => p.Key)
            .ToArray();

        return Results.Ok(new
        {
            enabled = true,
            network = result.Network,
            range = result.RangeKey,
            bucketSeconds = result.BucketSeconds,
            oldestMs = result.OldestUtc?.ToUnixTimeMilliseconds(),
            availableRanges = available,
            points = result.Points.Select(p => new
            {
                t = p.BucketUtc.ToUnixTimeMilliseconds(),
                usd = p.AvgUsdPerTx,
                native = p.AvgNative,
                n = p.Samples
            })
        });
    }
    catch (OperationCanceledException) { throw; }
    catch
    {
        return Results.Ok(new { enabled = false, points = Array.Empty<object>() });
    }
});

// ── Sponsor proxy (/api/sponsors) ────────────────────────────────────────────
// Fetches the active sponsor list from Monerica server-side (avoids CORS),
// caches for a configurable TTL, served to the browser as same-origin JSON.
// Config keys (appsettings.json):
//   Sponsors:SourceUrl        — upstream JSON endpoint
//   Sponsors:CacheTtlMinutes  — how long to cache the response (default: 5)
var _sponsorCache = string.Empty;
var _sponsorCachedAt = DateTime.MinValue;
var _sponsorCacheTtl = TimeSpan.FromMinutes(
    builder.Configuration.GetValue<int>("Sponsors:CacheTtlMinutes", 5));
var _sponsorLock = new SemaphoreSlim(1, 1);

// ── Monero payment invoice (/api/invoice) ────────────────────────────────────
// Returns an SVG image with a scannable monero: QR code for the given address + amount.
app.MapGet("/api/invoice", (string? address, decimal xmr, decimal? usd) =>
{
    address = (address ?? string.Empty).Trim();
    if (!CryptoPriceNow.Web.Services.InvoiceBuilder.IsValidAddress(address) || xmr <= 0m)
    {
        return Results.BadRequest("Invalid Monero address or amount.");
    }

    var svg = CryptoPriceNow.Web.Services.InvoiceBuilder.BuildSvg(
        address, xmr, usd, DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm"));
    return Results.Content(svg, "image/svg+xml");
});

app.MapGet("/api/sponsors", async (IHttpClientFactory httpFactory, CancellationToken ct) =>
{
    if (!string.IsNullOrEmpty(_sponsorCache) && DateTime.UtcNow - _sponsorCachedAt < _sponsorCacheTtl)
        return Results.Content(_sponsorCache, "application/json");

    await _sponsorLock.WaitAsync(ct);
    try
    {
        if (!string.IsNullOrEmpty(_sponsorCache) && DateTime.UtcNow - _sponsorCachedAt < _sponsorCacheTtl)
            return Results.Content(_sponsorCache, "application/json");

        var sponsorUrl = app.Configuration["Sponsors:SourceUrl"];

        var client = httpFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        var json = await client.GetStringAsync(sponsorUrl, ct);
        _sponsorCache = json;
        _sponsorCachedAt = DateTime.UtcNow;
        return Results.Content(json, "application/json");
    }
    catch
    {
        return Results.Content(string.IsNullOrEmpty(_sponsorCache) ? "[]" : _sponsorCache, "application/json");
    }
    finally
    {
        _sponsorLock.Release();
    }
});

// Diagnostic only: hits the exchange's live currency API, so never expose it in production.
if (app.Environment.IsDevelopment())
{
    app.MapGet("/debug/{exchange}/currencies", async (
        [FromServices] IPriceService prices,
        string exchange,
        CancellationToken ct) =>
    {
        var list = await prices.GetCurrenciesAsync(exchange, ct);
        return Results.Ok(list);
    });
}

app.Run();