using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace CryptoPriceNow.Web.Support;

/// <summary>What the Monerica directory publishes about one listing (from its public data file).</summary>
public sealed record MonericaListing(
    string Slug,
    string Name,
    string Status,
    string? Description,
    string? KycPolicy,
    string? Liquidity,
    string? Rates,
    string? JavaScript,
    bool HasTorMirror,
    DateOnly? Founded,
    DateOnly? Added,
    double? Rating,
    int Reviews,
    IReadOnlyList<string> CountriesNotServed)
{
    public string ProfileUrl => $"https://monerica.com/site/{Slug}";

    /// <summary>Listings in good standing. Anything else gets a caution line instead of a profile.</summary>
    public bool InGoodStanding => Status is "Verified" or "Admitted";
}

/// <summary>One question and its plain-language answer for an exchange page.</summary>
public sealed record ExchangeFact(string Question, string Answer);

/// <summary>
/// Reads Monerica's public listing file (one request, cached for 12 hours) so exchange pages can
/// show each exchange's KYC policy, liquidity, rate type and review score next to its prices.
/// The file is served from a CDN and holds no private data.
/// </summary>
public sealed class MonericaDirectoryService
{
    public const string SourceUrl = "https://monerica.com/data.json";
    private const string CacheKey = "monerica:listings";

    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private IReadOnlyDictionary<string, MonericaListing>? _lastGood;

    public MonericaDirectoryService(IHttpClientFactory http, IMemoryCache cache)
    {
        _http = http;
        _cache = cache;
    }

    /// <summary>The listing with this slug, or null when there is none or the file is unreachable.</summary>
    public async Task<MonericaListing?> FindAsync(string slug, CancellationToken ct)
    {
        var all = await GetAllAsync(ct);
        return all is not null && all.TryGetValue(slug, out var listing) ? listing : null;
    }

    private async Task<IReadOnlyDictionary<string, MonericaListing>?> GetAllAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(CacheKey, out IReadOnlyDictionary<string, MonericaListing>? cached))
        {
            return cached;
        }

        IReadOnlyDictionary<string, MonericaListing>? fresh = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var json = await _http.CreateClient().GetStringAsync(SourceUrl, timeout.Token);
            fresh = Parse(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Unreachable or malformed: keep showing the last good copy and retry soon.
        }

        if (fresh is { Count: > 0 })
        {
            _lastGood = fresh;
            _cache.Set(CacheKey, fresh, TimeSpan.FromHours(12));
            return fresh;
        }

        _cache.Set(CacheKey, _lastGood, TimeSpan.FromMinutes(10));
        return _lastGood;
    }

    /// <summary>Parses the data file into listings keyed by slug.</summary>
    public static IReadOnlyDictionary<string, MonericaListing> Parse(string json)
    {
        var result = new Dictionary<string, MonericaListing>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("listings", out var listings) || listings.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var l in listings.EnumerateArray())
        {
            var slug = Str(l, "slug");
            var name = Str(l, "name");
            if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            double? rating = null;
            var reviews = 0;
            if (l.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Object)
            {
                if (r.TryGetProperty("average", out var avg) && avg.TryGetDouble(out var a))
                {
                    rating = a;
                }

                if (r.TryGetProperty("reviews", out var n) && n.TryGetInt32(out var count))
                {
                    reviews = count;
                }
            }

            var hasTor = false;
            if (l.TryGetProperty("otherLinks", out var links) && links.ValueKind == JsonValueKind.Array)
            {
                hasTor = links.EnumerateArray().Any(x => (Str(x, "url") ?? string.Empty).Contains(".onion", StringComparison.OrdinalIgnoreCase));
            }

            var notServed = new List<string>();
            if (l.TryGetProperty("restrictions", out var res) && res.ValueKind == JsonValueKind.Object
                && res.TryGetProperty("countriesNotServed", out var cs) && cs.ValueKind == JsonValueKind.Array)
            {
                notServed.AddRange(cs.EnumerateArray().Select(c => c.GetString()).Where(c => !string.IsNullOrWhiteSpace(c))!);
            }

            result[slug!] = new MonericaListing(
                slug!, name!, Str(l, "status") ?? string.Empty, Str(l, "description"), Str(l, "kycPolicy"),
                Str(l, "liquidity"), Str(l, "rates"), Str(l, "javascript"), hasTor,
                Date(l, "founded"), Date(l, "added"), rating, reviews, notServed);
        }

        return result;
    }

    /// <summary>
    /// Plain-language questions and answers built only from what the listing states. A fact the
    /// listing does not give produces no question, so nothing is guessed.
    /// </summary>
    public static IReadOnlyList<ExchangeFact> Facts(MonericaListing l, string name)
    {
        var facts = new List<ExchangeFact>();

        var kyc = l.KycPolicy switch
        {
            "Guaranteed No KYC" => $"No. {name} states that it never asks for identity documents.",
            "Rare KYC" => $"Rarely. {name} does not ask for ID on normal swaps, but says it can in unusual cases.",
            "Shotgun KYC" => $"Not up front, but it can. {name} lets you swap without ID, and may hold a swap and ask for identity documents if its checks flag the transaction.",
            "Mandatory KYC" => $"Yes. {name} requires identity verification.",
            "Varies By Provider" => $"It depends on the provider. {name} compares several exchanges, and each has its own KYC policy.",
            _ => null,
        };
        if (kyc is not null)
        {
            facts.Add(new ExchangeFact($"Does {name} require KYC?", kyc));
        }

        var liquidity = l.Liquidity switch
        {
            "Own" => $"{name} fills swaps from its own reserves.",
            "Third Party" => $"{name} routes swaps through other exchanges or liquidity providers, so the final rate and any checks also depend on them.",
            "Mixed" or "Own & Third-Party" => $"{name} uses both its own reserves and outside providers.",
            "Varies By Provider" => $"{name} compares several providers, so liquidity depends on the one you pick.",
            _ => null,
        };
        if (liquidity is not null)
        {
            facts.Add(new ExchangeFact($"Where does {name} get its liquidity?", liquidity));
        }

        var rates = l.Rates switch
        {
            "Fixed" => $"Fixed. The amount you are quoted is the amount you receive, as long as you pay in time.",
            "Float" => $"Floating. The rate moves with the market until your deposit confirms, so the final amount can be a little higher or lower than the quote.",
            "Fixed & Float" => $"Both. You can lock a fixed rate, or take a floating rate that follows the market until your deposit confirms.",
            _ => null,
        };
        if (rates is not null)
        {
            facts.Add(new ExchangeFact($"Does {name} offer fixed or floating rates?", rates));
        }

        if (l.HasTorMirror || l.JavaScript is "None" or "Optional")
        {
            var parts = new List<string>();
            if (l.HasTorMirror)
            {
                parts.Add("it has a Tor (.onion) address, listed on its Monerica profile");
            }

            if (l.JavaScript is "None" or "Optional")
            {
                parts.Add("its site works with JavaScript turned off");
            }

            facts.Add(new ExchangeFact($"Can I use {name} over Tor?", "Yes: " + string.Join(", and ", parts) + "."));
        }

        if (l.CountriesNotServed.Count > 0)
        {
            facts.Add(new ExchangeFact(
                $"Which countries does {name} not serve?",
                $"{name} lists {l.CountriesNotServed.Count} {(l.CountriesNotServed.Count == 1 ? "country" : "countries")} it does not serve: {string.Join(", ", l.CountriesNotServed)}."));
        }

        if (l.Rating is double avg && l.Reviews > 0)
        {
            facts.Add(new ExchangeFact(
                $"What do users say about {name}?",
                $"{name} has {l.Reviews} {(l.Reviews == 1 ? "review" : "reviews")} on Monerica, averaging {avg.ToString("0.0", CultureInfo.InvariantCulture)} out of 5."));
        }

        return facts;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateOnly? Date(JsonElement e, string name) =>
        DateOnly.TryParse(Str(e, name), CultureInfo.InvariantCulture, out var d) ? d : null;
}
