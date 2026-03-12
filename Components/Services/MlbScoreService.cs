using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace My_Practice_AI_Site.Components.Services
{
    public record TeamScore(string Name, string Abbreviation, int? Score, bool IsHome);
    public record GameScore(string Id, string Status, TeamScore Home, TeamScore Away, bool HasMets);

    public class MlbScoreService
    {
        private readonly HttpClient _http;

        public MlbScoreService(IHttpClientFactory httpFactory)
        {
            _http = httpFactory.CreateClient();
        }

        // Uses ESPN public scoreboard JSON endpoint
        public async Task<List<GameScore>> GetScoreboardAsync(CancellationToken ct = default)
        {
            var url = "https://site.api.espn.com/apis/site/v2/sports/baseball/mlb/scoreboard";
            using var resp = await _http.GetAsync(url, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: ct) ?? JsonDocument.Parse("{}");

            var results = new List<GameScore>();

            if (!doc.RootElement.TryGetProperty("events", out var events)) return results;

            foreach (var ev in events.EnumerateArray())
            {
                try
                {
                    var id = ev.GetProperty("id").GetString() ?? Guid.NewGuid().ToString();
                    var status = ev.GetProperty("status").GetProperty("type").GetProperty("description").GetString() ?? "Unknown";

                    var competitions = ev.GetProperty("competitions");
                    if (competitions.GetArrayLength() == 0) continue;
                    var comp = competitions[0];

                    TeamScore? home = null;
                    TeamScore? away = null;
                    bool hasMets = false;

                    if (comp.TryGetProperty("competitors", out var competitors))
                    {
                        foreach (var c in competitors.EnumerateArray())
                        {
                            var team = c.GetProperty("team");
                            var name = team.GetProperty("displayName").GetString() ?? "";
                            var abbr = team.GetProperty("abbreviation").GetString() ?? "";
                            var homeAway = c.GetProperty("homeAway").GetString() ?? "home";
                            int? score = null;
                            if (c.TryGetProperty("score", out var s) && s.ValueKind != JsonValueKind.Null && s.GetString() is string ss && int.TryParse(ss, out var si))
                                score = si;

                            var ts = new TeamScore(name, abbr, score, homeAway.Equals("home", StringComparison.OrdinalIgnoreCase));
                            if (ts.IsHome) home = ts; else away = ts;

                            if (name.Contains("Mets", StringComparison.OrdinalIgnoreCase) || abbr.Equals("NYM", StringComparison.OrdinalIgnoreCase))
                                hasMets = true;
                        }
                    }

                    if (home != null && away != null)
                    {
                        results.Add(new GameScore(id, status, home, away, hasMets));
                    }
                }
                catch
                {
                    // ignore malformed event entry
                }
            }

            return results;
        }
    }
}