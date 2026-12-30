using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

public sealed record NewsEventCluster(
    string EventKey,
    IReadOnlyList<NewsItem> Articles,
    IReadOnlyList<string> Sources,
    IReadOnlyList<string> IdentityKeys,
    IReadOnlyList<string> IdentityTitles);

public static partial class EventIdentity
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "being", "by", "can", "could", "did", "do", "does",
        "for", "from", "had", "has", "have", "how", "may", "might", "must",
        "in", "into", "is", "it", "its", "new", "of", "on", "or", "that", "the", "their", "this",
        "shall", "should", "to", "up", "was", "were", "what", "when", "will", "with", "would", "you", "your"
    };

    private static readonly HashSet<string> GenericVersionMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "version", "ver", "release", "released", "update", "updated", "build", "preview", "beta", "alpha",
        "stable", "rc", "edition"
    };

    private static readonly HashSet<string> StrongVersionMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "version", "ver", "build", "edition"
    };

    private static readonly HashSet<string> IncidentalCalendarContexts = new(StringComparer.OrdinalIgnoreCase)
    {
        "ces", "wwdc", "gdc", "conference", "conf", "summit", "keynote", "expo", "event",
        "january", "february", "march", "april", "may", "june", "july", "august", "september",
        "october", "november", "december", "jan", "feb", "mar", "apr", "jun", "jul", "aug", "sep",
        "sept", "oct", "nov", "dec", "today", "tomorrow", "yesterday", "roadmap", "forecast"
    };

    private static readonly HashSet<string> NarrativeNumberContexts = new(StringComparer.OrdinalIgnoreCase)
    {
        "announces", "announced", "introduces", "introduced", "launches", "launched", "releases", "released",
        "reports", "reported", "says", "said", "adds", "added", "cuts", "cut", "raises", "raised", "ships",
        "shipped", "unveils", "unveiled", "shows", "showed", "targets", "targeted", "expects", "expected",
        "gets", "got", "includes", "included", "requires", "required", "supports", "supported", "uses", "used"
    };

    private static readonly HashSet<string> DirectionalModifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "agreed", "agrees", "finally", "formally", "officially", "plans", "reportedly", "successfully",
        "today", "yesterday"
    };

    [Flags]
    private enum ClaimStatus
    {
        None = 0,
        Negated = 1,
        Cancelled = 2,
        Delayed = 4,
        Withdrawn = 8,
        Suspended = 16,
        Denied = 32,
        Resumed = 64
    }

    public static IReadOnlyList<NewsEventCluster> Cluster(
        IEnumerable<NewsItem> articles,
        double similarityThreshold)
    {
        var clusters = new List<List<NewsItem>>();
        foreach (var article in articles.OrderByDescending(item => item.Published))
        {
            var articleTokens = Tokens(article.Title);
            var bestCluster = -1;
            var bestSimilarity = 0d;

            for (var i = 0; i < clusters.Count; i++)
            {
                if (!clusters[i].All(member => CanCluster(article.Title, member.Title)))
                    continue;

                var similarity = clusters[i]
                    .Select(member => Similarity(articleTokens, Tokens(member.Title)))
                    .DefaultIfEmpty(0)
                    .Max();
                if (similarity > bestSimilarity)
                {
                    bestSimilarity = similarity;
                    bestCluster = i;
                }
            }

            if (bestCluster >= 0 && bestSimilarity >= similarityThreshold)
                clusters[bestCluster].Add(article);
            else
                clusters.Add(new List<NewsItem> { article });
        }

        return clusters.Select(cluster =>
        {
            var identities = cluster
                .Select(article => new { Key = KeyFor(article), article.Title })
                .GroupBy(identity => identity.Key, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(identity => identity.Key, StringComparer.Ordinal)
                .ToList();
            var identityKeys = identities.Select(identity => identity.Key).ToList();
            var identityTitles = identities.Select(identity => identity.Title).ToList();
            var eventKey = identityKeys.First();
            var sources = cluster
                .GroupBy(PublisherIdentity.For, StringComparer.OrdinalIgnoreCase)
                .Select(group => group
                    .OrderByDescending(article => article.Published)
                    .Select(article => article.Source)
                    .FirstOrDefault(source => !string.IsNullOrWhiteSpace(source))
                    ?? group.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new NewsEventCluster(eventKey, cluster, sources, identityKeys, identityTitles);
        }).ToList();
    }

    public static string ContentFingerprint(NewsItem article)
    {
        static string Visible(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";
            var visible = InlineMarkup().Replace(text, "");
            return Whitespace().Replace(ArticleText.ToPlainText(visible), " ").Trim().Normalize();
        }

        var content = Visible(article.Title) + "\n" + Visible(article.Summary);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }

    // A correction must not share the delivery identity of an unchanged headline.
    internal static string RevisionKey(string link, ContentRevision revision) =>
        HashSeed($"{link}\n{revision.Count}\n{revision.Fingerprint}");

    public static string KeyFor(NewsItem article)
    {
        var titleKey = KeyForTitle(article.Title);
        if (!string.IsNullOrWhiteSpace(titleKey))
            return titleKey;

        return HashSeed(ArticleSelector.CanonicalizeLink(article.Link));
    }

    public static string KeyForTitle(string title)
    {
        var seed = Signature(title);
        return seed.Length == 0 ? "" : HashSeed(seed);
    }

    public static string Signature(string title)
    {
        var signature = string.Join(' ', Tokens(title)
            .Select(token => NormalizeDirectionalVerb(token) ?? token)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));
        var direction = DirectionalSignature(title);
        if (!string.IsNullOrWhiteSpace(direction))
            signature += " | " + direction;
        var status = ClaimStatusFor(title);
        return status == ClaimStatus.None ? signature : signature + " | status:" + (int)status;
    }

    public static double TitleSimilarity(string left, string right) =>
        CanCluster(left, right) ? Similarity(Tokens(left), Tokens(right)) : 0;

    public static bool ReviewedVersionCanSuppress(
        string reviewedTitle,
        IEnumerable<string> incomingTitles)
    {
        var reviewedNumeric = NumericIdentityTokens(reviewedTitle);
        foreach (var incomingTitle in incomingTitles)
        {
            if (!ClaimsAreCompatible(reviewedTitle, incomingTitle))
                return false;

            var incomingNumeric = NumericIdentityTokens(incomingTitle);
            if (incomingNumeric.Count > 0
                && (reviewedNumeric.Count == 0
                    || !NumericIdentitiesAreCompatible(incomingNumeric, reviewedNumeric)))
            {
                return false;
            }
        }
        return true;
    }

    private static bool CanCluster(string left, string right)
    {
        if (!ClaimsAreCompatible(left, right))
            return false;

        var leftNumeric = NumericIdentityTokens(left);
        var rightNumeric = NumericIdentityTokens(right);
        return leftNumeric.Count == 0
            || rightNumeric.Count == 0
            || NumericIdentitiesAreCompatible(leftNumeric, rightNumeric);
    }

    private static bool ClaimsAreCompatible(string left, string right)
    {
        // Unknown scope is not proof of agreement: keep materially different statuses separate.
        if (ClaimStatusFor(left) != ClaimStatusFor(right))
            return false;

        var leftDirection = DirectionalSignature(left);
        var rightDirection = DirectionalSignature(right);
        return string.IsNullOrWhiteSpace(leftDirection)
            || string.IsNullOrWhiteSpace(rightDirection)
            || string.Equals(leftDirection, rightDirection, StringComparison.Ordinal);
    }

    private static ClaimStatus ClaimStatusFor(string title)
    {
        var plainTitle = ArticleText.ToPlainText(title).ToLowerInvariant();
        var status = NegationPattern().IsMatch(plainTitle) ? ClaimStatus.Negated : ClaimStatus.None;
        foreach (var match in TokenPattern().EnumerateMatches(plainTitle))
        {
            status |= plainTitle.AsSpan(match.Index, match.Length) switch
            {
                "cancel" or "cancels" or "canceled" or "cancelled" or "cancellation" => ClaimStatus.Cancelled,
                "delay" or "delays" or "delayed" or "postpone" or "postpones" or "postponed" => ClaimStatus.Delayed,
                "withdraw" or "withdraws" or "withdrawn" or "withdrawal" or "retract" or "retracts" or "retracted" or "retraction" => ClaimStatus.Withdrawn,
                "hold" or "holds" or "suspend" or "suspends" or "suspended" or "suspension" => ClaimStatus.Suspended,
                "deny" or "denies" or "denied" or "denial" => ClaimStatus.Denied,
                "resume" or "resumes" or "resumed" or "reinstate" or "reinstates" or "reinstated" => ClaimStatus.Resumed,
                _ => ClaimStatus.None
            };
        }
        return status;
    }

    private static bool NumericIdentitiesAreCompatible(
        IReadOnlySet<string> left,
        IReadOnlySet<string> right)
    {
        var leftNumbers = left.Where(token => !token.Contains(':')).ToHashSet(StringComparer.Ordinal);
        var rightNumbers = right.Where(token => !token.Contains(':')).ToHashSet(StringComparer.Ordinal);
        if (!leftNumbers.SetEquals(rightNumbers))
            return false;

        var leftContexts = left.Where(token => token.Contains(':')).ToList();
        var rightContexts = right.Where(token => token.Contains(':')).ToList();
        return leftContexts.Count == 0
            || rightContexts.Count == 0
            || leftContexts.Any(leftContext => rightContexts.Any(rightContext =>
                ProductVersionContextMatches(leftContext, rightContext)));
    }

    private static bool ProductVersionContextMatches(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || left.EndsWith(":" + right, StringComparison.Ordinal)
        || right.EndsWith(":" + left, StringComparison.Ordinal);

    private static HashSet<string> NumericIdentityTokens(string value)
    {
        var sanitized = PercentagePattern().Replace(value, " ");
        sanitized = CurrencyNumberPattern().Replace(sanitized, " ");
        sanitized = MultiplierPattern().Replace(sanitized, " ");
        sanitized = QuantityPattern().Replace(sanitized, " ");
        var tokens = OrderedTokens(sanitized);
        var identities = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < tokens.Count; i++)
        {
            var numericToken = tokens[i];
            if (!numericToken.Any(char.IsDigit) || IsIncidentalPeriodToken(numericToken))
                continue;

            var strongVersionContext = HasStrongVersionMarkerBefore(tokens, i);
            var productPhrase = FindPrecedingProductPhrase(tokens, i);
            if (IsLikelyCalendarYear(numericToken)
                && ProductPhraseHasIncidentalCalendarContext(productPhrase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(productPhrase) && strongVersionContext)
                productPhrase = FindFollowingProductPhrase(tokens, i);

            if (string.IsNullOrWhiteSpace(productPhrase))
                continue;

            identities.Add(numericToken);
            identities.Add($"{productPhrase}:{numericToken}");
        }

        return identities;
    }

    private static string? DirectionalSignature(string value)
    {
        var tokens = AllOrderedTokens(value);
        for (var i = 0; i < tokens.Count; i++)
        {
            var verb = NormalizeDirectionalVerb(tokens[i]);
            if (verb is null)
                continue;

            var passiveBy = FindPassiveBy(tokens, i);
            var actor = passiveBy >= 0
                ? FindDirectionalActor(tokens, passiveBy + 1, 1)
                : FindDirectionalActor(tokens, i - 1, -1);
            var target = passiveBy >= 0
                ? FindDirectionalActor(tokens, i - 1, -1)
                : FindDirectionalActor(tokens, i + 1, 1);
            if (!string.IsNullOrWhiteSpace(actor) && !string.IsNullOrWhiteSpace(target))
                return $"{actor}>{verb}>{target}";
        }
        return null;
    }

    private static int FindPassiveBy(IReadOnlyList<string> tokens, int verbIndex)
    {
        for (var i = verbIndex + 1; i < tokens.Count && i <= verbIndex + 3; i++)
        {
            if (tokens[i] == "by")
                return i;
            if (NormalizeDirectionalVerb(tokens[i]) is not null)
                break;
            if (!StopWords.Contains(tokens[i])
                && !DirectionalModifiers.Contains(tokens[i]))
            {
                break;
            }
        }
        return -1;
    }

    private static string? FindDirectionalActor(
        IReadOnlyList<string> tokens,
        int start,
        int direction)
    {
        for (var i = start; i >= 0 && i < tokens.Count; i += direction)
        {
            var token = tokens[i];
            if (!StopWords.Contains(token)
                && !DirectionalModifiers.Contains(token)
                && !GenericVersionMarkers.Contains(token)
                && NormalizeDirectionalVerb(token) is null)
            {
                return token;
            }
        }
        return null;
    }

    private static string? NormalizeDirectionalVerb(string token) => token switch
    {
        "acquire" or "acquired" or "acquires" or "acquiring" => "acquire",
        "appoint" or "appointed" or "appoints" or "appointing" => "appoint",
        "beat" or "beaten" or "beats" or "beating" => "beat",
        "bought" or "buy" or "buying" or "buys" => "buy",
        "defeat" or "defeated" or "defeating" or "defeats" => "defeat",
        "fire" or "fired" or "fires" or "firing" => "fire",
        "hire" or "hired" or "hires" or "hiring" => "hire",
        "replace" or "replaced" or "replaces" or "replacing" => "replace",
        "sue" or "sued" or "sues" or "suing" => "sue",
        _ => null
    };

    private static string FindPrecedingProductPhrase(IReadOnlyList<string> tokens, int numericIndex)
    {
        var parts = new List<string>();
        for (var i = numericIndex - 1; i >= 0 && parts.Count < 4; i--)
        {
            var token = tokens[i];
            if (token.Any(char.IsDigit) || NarrativeNumberContexts.Contains(token))
                break;
            if (GenericVersionMarkers.Contains(token))
                continue;
            parts.Add(token);
        }

        parts.Reverse();
        return string.Join(':', parts);
    }

    private static string FindFollowingProductPhrase(IReadOnlyList<string> tokens, int numericIndex)
    {
        var parts = new List<string>();
        for (var i = numericIndex + 1; i < tokens.Count && parts.Count < 4; i++)
        {
            var token = tokens[i];
            if (token.Any(char.IsDigit)
                || NarrativeNumberContexts.Contains(token)
                || IncidentalCalendarContexts.Contains(token))
            {
                break;
            }
            if (GenericVersionMarkers.Contains(token))
            {
                if (parts.Count > 0)
                    break;
                continue;
            }
            parts.Add(token);
        }
        return string.Join(':', parts);
    }

    private static bool ProductPhraseHasIncidentalCalendarContext(string productPhrase) =>
        productPhrase.Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Any(IncidentalCalendarContexts.Contains);

    private static bool HasStrongVersionMarkerBefore(IReadOnlyList<string> tokens, int numericIndex)
    {
        for (var i = Math.Max(0, numericIndex - 2); i < numericIndex; i++)
        {
            if (StrongVersionMarkers.Contains(tokens[i]))
                return true;
        }
        return false;
    }

    private static bool IsLikelyCalendarYear(string token) =>
        token.Length == 4
        && int.TryParse(token, out var year)
        && year is >= 1900 and <= 2100;

    private static bool IsIncidentalPeriodToken(string token) =>
        Regex.IsMatch(token, @"^(?:q[1-4]|h[12]|fy\d{2,4})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static HashSet<string> Tokens(string value) =>
        OrderedTokens(value).ToHashSet(StringComparer.Ordinal);

    private static List<string> OrderedTokens(string value)
    {
        return AllOrderedTokens(value)
            .Where(token => !StopWords.Contains(token))
            .ToList();
    }

    private static List<string> AllOrderedTokens(string value)
    {
        var normalized = LetterVersionSeparatorPattern().Replace(ArticleText.ToPlainText(value).ToLowerInvariant(), " ");
        normalized = ConventionalVersionPrefixPattern().Replace(normalized, "");
        return TokenPattern().Matches(normalized).Cast<Match>()
            .Select(match => match.Value.Trim('.', '-', '_'))
            .Where(token => token.Length >= 2 || token.Any(char.IsDigit))
            .ToList();
    }

    private static double Similarity(IReadOnlySet<string> left, IReadOnlySet<string> right)
    {
        if (left.Count == 0 || right.Count == 0)
            return 0;

        var intersection = left.Count(right.Contains);
        var union = left.Count + right.Count - intersection;
        return union == 0 ? 0 : (double)intersection / union;
    }

    private static string HashSeed(string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..24]
            .ToLowerInvariant();

    [GeneratedRegex(@"<!--.*?-->|<(script|style)\b[^>]*>.*?</\1\s*>|</?(?:a|b|em|i|u|s|span|strong|small|mark|font|sup|sub|code)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex InlineMarkup();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\b(?:not|no|never|neither|nor|without|cannot)\b|n['’]t\b", RegexOptions.CultureInvariant)]
    private static partial Regex NegationPattern();

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}+#._-]*", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"(?<=[\p{L}])[-_](?=\d)", RegexOptions.CultureInvariant)]
    private static partial Regex LetterVersionSeparatorPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])v(?=\d)", RegexOptions.CultureInvariant)]
    private static partial Regex ConventionalVersionPrefixPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])\d+(?:[.,]\d+)?\s*(?:%|percent(?:age)?(?:\s+points?)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PercentagePattern();

    [GeneratedRegex(@"[$€£¥]\s*\d+(?:[.,]\d+)*", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyNumberPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])\d+(?:\.\d+)?x(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MultiplierPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])\d+(?:[.,]\d+)?\s*(?:thousand|million|billion|trillion|users?|customers?|parameters?|tokens?|gb|tb|mb|fps|hz|watts?|days?|weeks?|months?|years?|hours?|minutes?|seconds?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuantityPattern();
}
