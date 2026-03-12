using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HtmlAgilityPack;

namespace My_Practice_AI_Site.Components.Services
{
    public record MoxDeck(string Title, string Url);
    public record MtgGoldfishResult(string Date, string Event, string Format, string DeckTitle, string DeckUrl, string Finish, string Summary);

    public class MtgScraperService
    {
        private readonly HttpClient _http;

        public MtgScraperService(IHttpClientFactory httpFactory)
        {
            _http = httpFactory.CreateClient();
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; InnistradRevServiceScraper/1.0)");
        }

        // Kept for compatibility; optional.
        public async Task<List<MoxDeck>> GetMoxfieldDecksAsync(string username, CancellationToken ct = default)
        {
            var url = $"https://moxfield.com/users/{username}";
            var html = await _http.GetStringAsync(url, ct);
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var results = new List<MoxDeck>();
            var nodes = doc.DocumentNode.SelectNodes("//a[contains(@href,'/decks/') or contains(@href,'/deck/') - '']");
            if (nodes == null) return results;

            foreach (var a in nodes)
            {
                var href = a.GetAttributeValue("href", string.Empty);
                if (string.IsNullOrWhiteSpace(href)) continue;
                var text = Clean(a.InnerText);
                if (string.IsNullOrWhiteSpace(text)) text = "Deck";
                var full = href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? href : $"https://moxfield.com{href}";
                if (results.Any(r => r.Url == full)) continue;
                results.Add(new MoxDeck(text, full));
            }

            return results;
        }

        // Focused: extract Date, Event, Format, Deck, Finish from mtggoldfish player page.
        public async Task<List<MtgGoldfishResult>> GetGoldfishHighlightsAsync(string playerUrl, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(playerUrl)) throw new ArgumentException("playerUrl is required", nameof(playerUrl));
            var html = await _http.GetStringAsync(playerUrl, ct);
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var results = new List<MtgGoldfishResult>();

            // Find candidate tables that look like results (headers containing expected columns)
            var tables = doc.DocumentNode.SelectNodes("//table") ?? Enumerable.Empty<HtmlNode>();
            foreach (var table in tables)
            {
                // locate header cells (thead preferred, fallback to first row)
                var headerCells = table.SelectNodes(".//thead//th")
                               ?? table.SelectNodes(".//tr[1]/th")
                               ?? table.SelectNodes(".//tr[1]/td");

                if (headerCells == null) continue;

                var headers = headerCells.Select(h => Normalize(h.InnerText)).ToList();

                // detect important columns
                int idxDate = IndexOf(headers, new[] { "date", "when" });
                int idxEvent = IndexOf(headers, new[] { "event", "tournament", "name" });
                int idxFormat = IndexOf(headers, new[] { "format", "type" });
                int idxDeck = IndexOf(headers, new[] { "deck", "list", "decklist", "deck name", "deck title" });
                int idxFinish = IndexOf(headers, new[] { "finish", "placing", "result", "place", "position" });

                // require at least an event or deck column so we don't parse irrelevant tables
                if (idxEvent < 0 && idxDeck < 0) continue;

                // rows: prefer tbody/tr. If header was derived from first tr, then skip first row when selecting tr.
                var rows = table.SelectNodes(".//tbody/tr")?.Cast<HtmlNode>()
                           ?? table.SelectNodes(".//tr[position() > 1]")?.Cast<HtmlNode>()
                           ?? Enumerable.Empty<HtmlNode>();

                if (!rows.Any()) continue;

                foreach (var row in rows)
                {
                    var cells = row.SelectNodes("./td")?.ToArray();
                    if (cells == null || cells.Length == 0) continue;

                    string date = idxDate >= 0 && idxDate < cells.Length ? Clean(cells[idxDate].InnerText) : "";
                    string ev = idxEvent >= 0 && idxEvent < cells.Length ? Clean(cells[idxEvent].InnerText) : "";
                    string format = idxFormat >= 0 && idxFormat < cells.Length ? Clean(cells[idxFormat].InnerText) : "";
                    string finish = idxFinish >= 0 && idxFinish < cells.Length ? Clean(cells[idxFinish].InnerText) : "";

                    string deckTitle = "";
                    string deckUrl = "";

                    if (idxDeck >= 0 && idxDeck < cells.Length)
                    {
                        var a = cells[idxDeck].SelectSingleNode(".//a");
                        if (a != null)
                        {
                            deckTitle = Clean(a.InnerText);
                            var href = a.GetAttributeValue("href", string.Empty);
                            deckUrl = ResolveUrl(playerUrl, href);
                        }
                        else
                        {
                            deckTitle = Clean(cells[idxDeck].InnerText);
                        }
                    }

                    // Only skip the explicit unwanted label; do not skip legitimate data rows (including the first).
                    if (deckTitle.Contains("User Submitted Deck", StringComparison.OrdinalIgnoreCase)) continue;

                    // If both event and deck title empty, skip
                    if (string.IsNullOrWhiteSpace(ev) && string.IsNullOrWhiteSpace(deckTitle)) continue;

                    var summary = $"{date} {ev} {format} {finish}".Trim();
                    results.Add(new MtgGoldfishResult(date, ev, format, deckTitle, deckUrl, finish, summary));
                }
            }

            // Fallback: anchor-based extraction (if no tables found)
            if (!results.Any())
            {
                var anchors = doc.DocumentNode.SelectNodes("//a[contains(@href,'/deck/') or contains(@href,'/event/') or contains(@href,'/player/')]");
                if (anchors != null)
                {
                    foreach (var a in anchors)
                    {
                        var href = a.GetAttributeValue("href", string.Empty);
                        if (string.IsNullOrWhiteSpace(href)) continue;

                        var deckTitle = Clean(a.InnerText);
                        if (string.IsNullOrWhiteSpace(deckTitle)) deckTitle = "Deck";
                        if (deckTitle.Contains("User Submitted Deck", StringComparison.OrdinalIgnoreCase)) continue;

                        var deckUrl = ResolveUrl(playerUrl, href);

                        // try to find nearby metadata in the same row/container
                        string date = "", format = "", finish = "", ev = "";

                        var container = a.AncestorsAndSelf().FirstOrDefault(n => n.Name == "tr" || n.Name == "li" || n.HasClass("result") || n.HasClass("row")) ?? a.ParentNode;
                        if (container != null)
                        {
                            var metaNodes = container.SelectNodes(".//span|.//div|.//p|.//td");
                            if (metaNodes != null)
                            {
                                foreach (var m in metaNodes)
                                {
                                    var txt = Clean(m.InnerText);
                                    if (string.IsNullOrWhiteSpace(txt)) continue;

                                    if (string.IsNullOrWhiteSpace(date) && (Regex.IsMatch(txt, @"\b\d{4}-\d{2}-\d{2}\b") || Regex.IsMatch(txt, @"\b\d{1,2}/\d{1,2}/\d{2,4}\b")))
                                    {
                                        date = txt;
                                        continue;
                                    }

                                    if (string.IsNullOrWhiteSpace(format) && Regex.IsMatch(txt, @"\b(Standard|Modern|Legacy|Pioneer|Historic|Limited|Commander|Vintage|Extended)\b", RegexOptions.IgnoreCase))
                                    {
                                        format = txt;
                                        continue;
                                    }

                                    if (string.IsNullOrWhiteSpace(finish) && (Regex.IsMatch(txt, @"\b\d+(st|nd|rd|th)\b") || Regex.IsMatch(txt, @"\b\d+/\d+\b") || Regex.IsMatch(txt, @"^\d+$")))
                                    {
                                        finish = txt;
                                        continue;
                                    }

                                    if (string.IsNullOrWhiteSpace(ev) && txt.Length > 3 && !txt.Equals(deckTitle, StringComparison.OrdinalIgnoreCase))
                                    {
                                        ev = txt;
                                    }
                                }
                            }
                        }

                        var summary = $"{date} {ev} {format} {finish}".Trim();
                        results.Add(new MtgGoldfishResult(date, ev, format, deckTitle, deckUrl, finish, summary));
                    }
                }
            }

            // Deduplicate: prefer DeckUrl when available, otherwise composite key
            var deduped = results
                .GroupBy(r => string.IsNullOrWhiteSpace(r.DeckUrl) ? $"{r.Date}|{r.Event}|{r.DeckTitle}" : r.DeckUrl)
                .Select(g => g.First())
                .ToList();

            return deduped;
        }

        private static string ResolveUrl(string baseUrl, string href)
        {
            if (string.IsNullOrWhiteSpace(href)) return string.Empty;
            if (href.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return href;
            try
            {
                var baseUri = new Uri(baseUrl);
                var resolved = new Uri(baseUri, href);
                return resolved.ToString();
            }
            catch
            {
                return href.StartsWith("/") ? $"https://www.mtggoldfish.com{href}" : href;
            }
        }

        private static string Normalize(string s) =>
            (s ?? string.Empty).Trim().ToLowerInvariant();

        private static int IndexOf(List<string> headers, string[] keywords)
        {
            for (int i = 0; i < headers.Count; i++)
            {
                foreach (var k in keywords)
                {
                    if (headers[i].Contains(k, StringComparison.OrdinalIgnoreCase)) return i;
                }
            }
            return -1;
        }

        private static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var de = HtmlEntity.DeEntitize(s);
            return Regex.Replace(de, @"\s+", " ").Trim();
        }
    }
}