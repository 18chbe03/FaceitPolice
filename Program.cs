using System.Globalization;

using System.Text;

using FaceitPolice.Models;

using FaceitPolice.Services;



// --------------------------------------------------

// INSTÄLLNINGAR

// --------------------------------------------------



const int PlayerStatsMatchLimit = 15;

const int MapStatsMatchLimit = 50;

const int ActivityDays = 30;

const int MinimumGroupPlayersPerMatch = 3;

const int MinimumGroupMatchesForRanking = 2;

const int MinimumGroupMatchesForAwards = 5;

const int MinimumMonthlyGroupMatches = 20;





// --------------------------------------------------

// ENVIRONMENT VARIABLES

// --------------------------------------------------



var faceitApiKey =

    Environment.GetEnvironmentVariable(

        "FACEIT_API_KEY")

    ?? throw new InvalidOperationException(

        "FACEIT_API_KEY saknas.");



var discordWebhook =

    Environment.GetEnvironmentVariable(

        "DISCORD_WEBHOOK_URL")

    ?? throw new InvalidOperationException(

        "DISCORD_WEBHOOK_URL saknas.");



var configuredBoardMessageId =

    Environment.GetEnvironmentVariable(

        "DISCORD_MESSAGE_ID");



var configuredTiltWatchMessageId =

    Environment.GetEnvironmentVariable(

        "TILT_WATCH_MESSAGE_ID");



var configuredMapStatsMessageId =

    Environment.GetEnvironmentVariable(

        "MAP_STATS_MESSAGE_ID");



var configuredAwardsMessageId =

    Environment.GetEnvironmentVariable(

        "AWARDS_MESSAGE_ID");



var monthlyDiscordWebhook =

    Environment.GetEnvironmentVariable(

        "MONTHLY_DISCORD_WEBHOOK_URL");



var playersConfig =

    Environment.GetEnvironmentVariable(

        "FACEIT_PLAYERS")

    ?? "chrillebille,BOSSEN-_-,ibbann,roevklo,raveleif,DILLicious,-__SMILE__-,fenUH,Willyo,Frodefrode3,vicyo,hebben8or,-starscream";





// --------------------------------------------------

// SERVICES

// --------------------------------------------------



using var httpClient =

    new HttpClient();



var faceitClient =

    new FaceitClient(

        httpClient,

        faceitApiKey);



var discordClient =

    new DiscordClient(

        httpClient,

        discordWebhook);



DiscordClient? monthlyDiscordClient =

    string.IsNullOrWhiteSpace(monthlyDiscordWebhook)

        ? null

        : new DiscordClient(

            httpClient,

            monthlyDiscordWebhook);



var historyService =

    new EloHistoryService();



var mapStatsService =

    new MapStatsService();



var groupMatchFilterService =

    new GroupMatchFilterService();



var faceitAdvancedStatsService =

    new FaceitAdvancedStatsService(

        httpClient,

        faceitApiKey);



var discordStateService =

    new DiscordMessageStateService();



var monthlyPlayerPublicationStateService =

    new MonthlyPlayerPublicationStateService();





// --------------------------------------------------

// LADDA STATE

// --------------------------------------------------



await historyService.LoadAsync();



var discordState =

    await discordStateService.LoadAsync();



var monthlyPublicationState =

    await monthlyPlayerPublicationStateService.LoadAsync();



var currentMonthKey =

    GetCurrentMonthKey();

// Sätt tydlig felstatus innan några Discord-anrop om månadskanalen saknas.
if (monthlyDiscordClient is null &&
    string.CompareOrdinal(currentMonthKey, "2026-11") >= 0)
{
    throw new InvalidOperationException(
        "MONTHLY_DISCORD_WEBHOOK_URL saknas. Konfigurera secret i GitHub Actions " +
        "så månadspriset kan publiceras.");
}



if (string.IsNullOrWhiteSpace(
        monthlyPublicationState.TrackingStartedMonth))
{

    monthlyPublicationState.TrackingStartedMonth =

        currentMonthKey;



    await monthlyPlayerPublicationStateService.SaveAsync(

        monthlyPublicationState);



    Console.WriteLine(

        $"📅 Månadens spelare börjar spåras från {currentMonthKey}. " +

        "Första priset publiceras när den månaden är avslutad.");

}



var previousCompletedMonth =

    GetPreviousCompletedMonthWindow();



var currentMonthWindow =

    GetCurrentMonthWindow();



// FACEIT:s sista matcher behöver hinna bli tillgängliga innan resultatet låses.
// Tidigast 03:00 svensk tid den första i månaden, även vid sommar-/vintertid.
var currentLocalTime = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, GetSwedenTimeZone());
var publicationReady =
    currentLocalTime.Day > 1 || currentLocalTime.TimeOfDay >= TimeSpan.FromHours(3);

// Kör ikapp den äldsta missade månaden, även om GitHub Actions varit nere
// över flera månadsskiften. Högst en månadsannons per körning.
MonthWindow? pendingMonthlyPublication = null;
if (monthlyDiscordClient is not null && publicationReady)
{
    if (!DateOnly.TryParseExact(
            monthlyPublicationState.TrackingStartedMonth + "-01",
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var trackingStart))
    {
        throw new InvalidOperationException(
            "TrackingStartedMonth i history/monthly-player-state.json är ogiltigt.");
    }

    for (var monthStart = trackingStart;
         monthStart <= previousCompletedMonth.StartDate;
         monthStart = monthStart.AddMonths(1))
    {
        var monthKey = monthStart.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (monthlyPublicationState.PublishedMonths.Contains(
                monthKey, StringComparer.OrdinalIgnoreCase))
            continue;

        pendingMonthlyPublication =
            GetPreviousCompletedMonthWindow(monthStart.AddMonths(1));
        break;
    }
}

// Env vinner över state.
// State används endast som fallback.

var awardsMessageId =
    configuredAwardsMessageId
    ?? discordState.AwardsMessageId;

var boardMessageId =
    configuredBoardMessageId
    ?? discordState.BoardMessageId;

var mapStatsMessageId =
    configuredMapStatsMessageId
    ?? discordState.MapStatsMessageId;

var tiltWatchMessageId =
    configuredTiltWatchMessageId
    ?? discordState.TiltWatchMessageId;





// --------------------------------------------------

// HÄMTA SPELARE

// --------------------------------------------------



var nicknames =

    playersConfig.Split(

        ',',

        StringSplitOptions.RemoveEmptyEntries |

        StringSplitOptions.TrimEntries);



MonthWindow? monthToPublish = pendingMonthlyPublication;



var fetchedPlayers =

    new List<FetchedPlayerData>();

// Publicera aldrig ett månadspris baserat på en ofullständig FACEIT-hämtning.
var monthlyFetchFailures = new List<string>();



var allPlayerStats =

    new List<FaceitStatsResponse>();



var monthlyAllPlayerStats =

    new List<FaceitStatsResponse>();



foreach (var nickname in nicknames)

{

    try

    {

        Console.WriteLine(

            $"Hämtar {nickname}...");



        var player =

            await faceitClient.GetPlayerAsync(

                nickname);



        if (player is null)

        {

            Console.WriteLine(

                $"Ingen FACEIT-spelare hittades för {nickname}.");

            if (monthToPublish is not null)
                monthlyFetchFailures.Add($"{nickname}: spelaren hittades inte");

            continue;

        }



        if (!player.Games.TryGetValue(

                "cs2",

                out var cs2))

        {

            Console.WriteLine(

                $"{nickname} saknar CS2-data.");

            if (monthToPublish is not null)
                monthlyFetchFailures.Add($"{nickname}: CS2-data saknas");

            continue;

        }



        // Hämta 50 matcher en gång.

        var fullStats =

            await faceitClient.GetRecentStatsAsync(

                player.PlayerId,

                MapStatsMatchLimit);



        var monthlyStats =

            new FaceitStatsResponse();



        if (monthToPublish is not null)

        {

            try

            {

                monthlyStats =

                    await faceitClient.GetStatsForPeriodAsync(

                        player.PlayerId,

                        monthToPublish.FromUtc,

                        monthToPublish.ToUtc);

            }

            catch (Exception ex)

            {

                Console.WriteLine(

                    $"⚠️ Månadsstatistik saknas för {nickname}: {ex.Message}");
                monthlyFetchFailures.Add($"{nickname}: månadsstatistik kunde inte hämtas ({ex.Message})");

            }

        }



        var activityMatches =

            await faceitClient.GetMatchCountAsync(

                player.PlayerId,

                ActivityDays);



        allPlayerStats.Add(

            fullStats);



        monthlyAllPlayerStats.Add(

            monthlyStats);



        fetchedPlayers.Add(

            new FetchedPlayerData

            {

                Player = player,

                Game = cs2,

                FullStats = fullStats,

                MonthlyStats = monthlyStats,

                ActivityMatches = activityMatches

            });

    }

    catch (Exception ex)

    {

        Console.WriteLine(

            $"FEL för {nickname}: {ex.Message}");

        if (monthToPublish is not null)
            monthlyFetchFailures.Add($"{nickname}: {ex.Message}");

    }

}



if (fetchedPlayers.Count == 0)

{

    throw new Exception(

        "Inga FACEIT-spelare kunde hämtas.");

}

// Nya körningar försöker igen automatiskt. Månaden förblir opublicerad.
if (monthToPublish is not null && monthlyFetchFailures.Count > 0)
{
    throw new InvalidOperationException(
        $"Avbryter publicering av {monthToPublish.Label}: ofullständig spelarlista/" +
        $"månadsstatistik: {string.Join("; ", monthlyFetchFailures)}");
}



// --------------------------------------------------

// GRUPPMATCHER

// --------------------------------------------------



var qualifiedMatchTeams =

    groupMatchFilterService.FindQualifiedMatchTeams(

        allPlayerStats,

        MinimumGroupPlayersPerMatch);



Console.WriteLine();

Console.WriteLine(

    $"👥 Hittade {qualifiedMatchTeams.Count} match/lag-kombinationer " +

    $"med minst {MinimumGroupPlayersPerMatch} spelare från gruppen.");


IReadOnlySet<string> monthlyQualifiedMatchTeams =

    new HashSet<string>(StringComparer.OrdinalIgnoreCase);



if (monthToPublish is not null)

{

    monthlyQualifiedMatchTeams =

        groupMatchFilterService.FindQualifiedMatchTeams(

            monthlyAllPlayerStats,

            MinimumGroupPlayersPerMatch);



    Console.WriteLine(

        $"📅 {monthToPublish.Label}: {monthlyQualifiedMatchTeams.Count} " +

        "gruppmatch/lag-kombinationer hittades.");

}

else

{

    Console.WriteLine(

        $"📅 Månadens spelare: inget nytt pris att publicera den här körningen.");

}



// --------------------------------------------------

// POWER RANKING + FACEIT ADVANCED

// --------------------------------------------------



var allPlayers =

    new List<PlayerLeaderboardEntry>();



var groupPlayerStats =

    new List<FaceitStatsResponse>();



var recentGroupStatsByPlayerId =

    new Dictionary<string, FaceitStatsResponse>(

        StringComparer.OrdinalIgnoreCase);



foreach (var fetchedPlayer in fetchedPlayers)

{

    // Kartstatistik: alla kvalificerade gruppmatcher bland de hämtade 50.

    var fullGroupStats =

        groupMatchFilterService.Filter(

            fetchedPlayer.FullStats,

            qualifiedMatchTeams);



    groupPlayerStats.Add(

        fullGroupStats);



    // Power Ranking: de senaste 15 matcherna totalt,

    // men endast kvalificerade gruppmatcher räknas.

    var latestMatches =

        TakeFirstMatches(

            fetchedPlayer.FullStats,

            PlayerStatsMatchLimit);



    var recentGroupStats =

        groupMatchFilterService.Filter(

            latestMatches,

            qualifiedMatchTeams);



    recentGroupStatsByPlayerId[

        fetchedPlayer.Player.PlayerId] =

        recentGroupStats;



    var calculated =

        CalculateStats(

            recentGroupStats);



    Console.WriteLine(

        $"👥 {fetchedPlayer.Player.Nickname}: " +

        $"{recentGroupStats.Items.Count}/{latestMatches.Items.Count} " +

        "av de senaste matcherna räknas som gruppmatcher.");



    allPlayers.Add(

        new PlayerLeaderboardEntry

        {

            PlayerId =

                fetchedPlayer.Player.PlayerId,



            Name =

                fetchedPlayer.Player.Nickname,



            Elo =

                fetchedPlayer.Game.Elo,



            Level =

                fetchedPlayer.Game.SkillLevel,



            Matches =

                calculated.Matches,



            ActivityMatches =

                fetchedPlayer.ActivityMatches,



            Wins =

                calculated.Wins,



            Losses =

                calculated.Losses,



            WinRate =

                calculated.WinRate,



            Kd =

                calculated.Kd,



            Kr =

                calculated.Kr,



            AverageKills =

                calculated.AverageKills,



            Adr =

                calculated.Adr,



            HeadshotPercentage =

                calculated.HeadshotPercentage,



            Streak =

                calculated.Streak,



            TotalKills =

                calculated.TotalKills,



            TotalMvps =

                calculated.TotalMvps,



            AverageMvps =

                calculated.AverageMvps,



            TripleKills =

                calculated.TripleKills,



            QuadroKills =

                calculated.QuadroKills,



            PentaKills =

                calculated.PentaKills

        });

}



var advancedInputs =

    allPlayers

        .Where(x =>

            x.Matches >= MinimumGroupMatchesForRanking)

        .Select(x =>

        {

            var stats =

                recentGroupStatsByPlayerId[x.PlayerId];



            var matchIds =

                stats.Items

                    .Select(item => item.Stats.MatchId)

                    .Where(matchId =>

                        !string.IsNullOrWhiteSpace(matchId))

                    .Distinct(StringComparer.OrdinalIgnoreCase)

                    .ToList();



            return new FaceitAdvancedStatsPlayerInput

            {

                PlayerId = x.PlayerId,

                Name = x.Name,

                MatchIds = matchIds

            };

        })

        .ToList();



var advancedStatsByPlayerId =

    await faceitAdvancedStatsService.CalculateAsync(

        advancedInputs,

        includeOpponentElo: true);



foreach (var player in allPlayers)

{

    if (!advancedStatsByPlayerId.TryGetValue(

            player.PlayerId,

            out var advanced))

    {

        continue;

    }



    player.AdvancedMatches =

        advanced.AnalyzedMatches;



    player.TotalEntryAttempts =

        advanced.TotalEntryAttempts;



    player.EntryAttemptsPerMatch =

        advanced.AverageEntryAttemptsPerMatch;



    player.EntryKillsPerMatch =

        advanced.AverageEntryKillsPerMatch;



    player.EntrySuccessPercentage =

        advanced.EntrySuccessPercentage;



    player.EntryRatePercentage =

        advanced.EntryRatePercentage;



    player.ClutchAttempts =

        advanced.TotalClutchAttempts;



    player.ClutchWinPercentage =

        advanced.ClutchWinPercentage;



    player.AssistsPerMatch =

        advanced.AverageAssistsPerMatch;



    player.PistolKillsPerMatch =

        advanced.AveragePistolKillsPerMatch;



    player.SniperKillsPerMatch =

        advanced.AverageSniperKillsPerMatch;



    player.FirstKillsPerMatch =

        advanced.AverageFirstKillsPerMatch;



    player.OneVsOneAttempts =

        advanced.TotalOneVsOneAttempts;



    player.OneVsOneWinPercentage =

        advanced.OneVsOneWinPercentage;



    player.UtilityUsagePerRound =

        advanced.UtilityUsagePerRound;



    player.UtilityDamagePerRound =

        advanced.UtilityDamagePerRound;



    player.EnemiesFlashedPerRound =

        advanced.EnemiesFlashedPerRound;



    player.FlashSuccessPercentage =

        advanced.FlashSuccessPercentage;



    player.AverageOpponentElo =

        advanced.AverageOpponentElo;

}



CalculateCowardiceIndexes(

    allPlayers

        .Where(x =>

            x.Matches >= MinimumGroupMatchesForRanking &&

            x.AdvancedMatches > 0)

        .ToList());



// --------------------------------------------------

// ELO-HISTORIK

// --------------------------------------------------



foreach (var player in allPlayers)

{

    player.EloDelta7Days =

        historyService.GetEloDelta(

            player.Name,

            player.Elo,

            7);



    historyService.AddSnapshot(

        player.Name,

        player.Elo);

}



await historyService.SaveAsync();



// --------------------------------------------------

// LIVEPROGNOS - MÅNADENS SPELARE

// --------------------------------------------------



var currentMonthStatsByPlayerId =

    new Dictionary<string, FaceitStatsResponse>(

        StringComparer.OrdinalIgnoreCase);



var currentMonthAllPlayerStats =

    new List<FaceitStatsResponse>();



foreach (var fetchedPlayer in fetchedPlayers)

{

    var currentMonthStats =

        FilterStatsToWindow(

            fetchedPlayer.FullStats,

            currentMonthWindow);



    currentMonthStatsByPlayerId[

        fetchedPlayer.Player.PlayerId] =

        currentMonthStats;



    currentMonthAllPlayerStats.Add(

        currentMonthStats);

}



var currentMonthQualifiedMatchTeams =

    groupMatchFilterService.FindQualifiedMatchTeams(

        currentMonthAllPlayerStats,

        MinimumGroupPlayersPerMatch);



var currentMonthPreviewPlayers =

    new List<MonthlyPlayerEntry>();



var currentMonthGroupStatsByPlayerId =

    new Dictionary<string, FaceitStatsResponse>(

        StringComparer.OrdinalIgnoreCase);



foreach (var fetchedPlayer in fetchedPlayers)

{

    var sourceStats =

        currentMonthStatsByPlayerId[

            fetchedPlayer.Player.PlayerId];



    var groupStats =

        groupMatchFilterService.Filter(

            sourceStats,

            currentMonthQualifiedMatchTeams);



    currentMonthGroupStatsByPlayerId[

        fetchedPlayer.Player.PlayerId] =

        groupStats;



    var calculated =

        CalculateStats(

            groupStats);



    currentMonthPreviewPlayers.Add(

        new MonthlyPlayerEntry

        {

            PlayerId = fetchedPlayer.Player.PlayerId,

            Name = fetchedPlayer.Player.Nickname,

            EloAtMonthEnd = fetchedPlayer.Game.Elo,

            EloDelta = historyService.GetEloDeltaFrom(

                fetchedPlayer.Player.Nickname,

                fetchedPlayer.Game.Elo,

                currentMonthWindow.StartDate),

            Matches = calculated.Matches,

            Wins = calculated.Wins,

            Losses = calculated.Losses,

            WinRate = calculated.WinRate,

            Kd = calculated.Kd,

            Adr = calculated.Adr,

            AverageMvps = calculated.AverageMvps

        });

}



var currentMonthAdvancedInputs =

    currentMonthPreviewPlayers

        .Where(x => x.Matches > 0)

        .Select(x =>

        {

            var stats =

                currentMonthGroupStatsByPlayerId[x.PlayerId];



            return new FaceitAdvancedStatsPlayerInput

            {

                PlayerId = x.PlayerId,

                Name = x.Name,

                MatchIds = stats.Items

                    .Select(item => item.Stats.MatchId)

                    .Where(matchId =>

                        !string.IsNullOrWhiteSpace(matchId))

                    .Distinct(StringComparer.OrdinalIgnoreCase)

                    .ToList()

            };

        })

        .ToList();



if (currentMonthAdvancedInputs.Count > 0)

{

    var currentMonthAdvancedStatsByPlayerId =

        await faceitAdvancedStatsService.CalculateAsync(

            currentMonthAdvancedInputs,

            includeOpponentElo: true);



    foreach (var player in currentMonthPreviewPlayers)

    {

        if (!currentMonthAdvancedStatsByPlayerId.TryGetValue(

                player.PlayerId,

                out var advanced))

        {

            continue;

        }



        player.AdvancedMatches =

            advanced.AnalyzedMatches;



        player.EntryKillsPerMatch =

            advanced.AverageEntryKillsPerMatch;



        player.EntrySuccessPercentage =

            advanced.EntrySuccessPercentage;

        CalculateMonthlyUnderdogBonus(

            player,

            currentMonthGroupStatsByPlayerId[player.PlayerId],

            advanced);

    }

}



foreach (var player in currentMonthPreviewPlayers)

{

    player.Score =

        CalculateMonthlyScore(

            player);

}



// Liveprognosen visar samma kvalificeringskrav som slutresultatet.
// Detta påverkar endast konsolutskriften – inga poäng eller månadsmeddelanden ändras.
var currentMonthEligibleRanking =
    currentMonthPreviewPlayers
        .Where(x => x.Matches >= MinimumMonthlyGroupMatches)
        .OrderByDescending(x => x.Score)
        .ThenByDescending(x => x.Matches)
        .ThenByDescending(x => x.Adr)
        .Take(3)
        .ToList();

var currentMonthChallengers =
    currentMonthPreviewPlayers
        .Where(x => x.Matches > 0 && x.Matches < MinimumMonthlyGroupMatches)
        .OrderByDescending(x => x.Score)
        .ThenByDescending(x => x.Matches)
        .ThenByDescending(x => x.Adr)
        .Take(3)
        .ToList();

Console.WriteLine();
Console.WriteLine(
    $"🔮 MÅNADENS SPELARE JUST NU — {currentMonthWindow.Label}");

if (currentMonthEligibleRanking.Count == 0)
{
    Console.WriteLine(
        $"Ingen spelare har ännu nått {MinimumMonthlyGroupMatches} gruppmatcher. " +
        "Ingen är kvalificerad till slutpallen just nu.");
}
else
{
    Console.WriteLine(
        $"🏆 KVALIFICERAD TOPP 3 — MINST {MinimumMonthlyGroupMatches} GRUPPMATCHER");

    var medals = new[] { "🏆", "🥈", "🥉" };

    for (var i = 0; i < currentMonthEligibleRanking.Count; i++)
    {
        var player = currentMonthEligibleRanking[i];

        Console.WriteLine(
            $"{medals[i]} {player.Name} — {player.Score:0.0}/100 • " +
            $"{player.Matches} gruppmatcher • " +
            $"{player.Kd:0.00} K/D • {player.Adr:0.0} ADR • " +
            $"{player.WinRate:0}% WR • {FormatMonthlyEloDelta(player.EloDelta)} • " +
            $"💪 +{player.UnderdogBonusPoints:0.0}p vs högre ELO " +
            $"({player.UnderdogPerformances} matcher)");
    }

    if (currentMonthEligibleRanking.Count < 3)
    {
        Console.WriteLine(
            $"ℹ️ Endast {currentMonthEligibleRanking.Count} " +
            $"spelare har nått {MinimumMonthlyGroupMatches} gruppmatcher ännu.");
    }
}

if (currentMonthChallengers.Count > 0)
{
    Console.WriteLine(
        $"⏳ UTMANARE — ÄNNU INTE KVALIFICERADE ({MinimumMonthlyGroupMatches} MATCHER KRÄVS)");

    foreach (var player in currentMonthChallengers)
    {
        var matchesRemaining = MinimumMonthlyGroupMatches - player.Matches;

        Console.WriteLine(
            $"▫️ {player.Name} — {player.Score:0.0}/100 • " +
            $"{player.Matches}/{MinimumMonthlyGroupMatches} gruppmatcher " +
            $"(saknar {matchesRemaining}) • " +
            $"{FormatMonthlyEloDelta(player.EloDelta)} • " +
            $"💪 +{player.UnderdogBonusPoints:0.0}p vs högre ELO " +
            $"({player.UnderdogPerformances} matcher)");
    }
}


// --------------------------------------------------

// MÅNADENS SPELARE

// --------------------------------------------------



string? monthlyMessage = null;



if (monthToPublish is not null)

{

    var monthlyPlayers =

        new List<MonthlyPlayerEntry>();



    var monthlyGroupStatsByPlayerId =

        new Dictionary<string, FaceitStatsResponse>(

            StringComparer.OrdinalIgnoreCase);



    foreach (var fetchedPlayer in fetchedPlayers)

    {

        var monthlyGroupStats =

            groupMatchFilterService.Filter(

                fetchedPlayer.MonthlyStats,

                monthlyQualifiedMatchTeams);



        monthlyGroupStatsByPlayerId[

            fetchedPlayer.Player.PlayerId] =

            monthlyGroupStats;



        var monthlyCalculated =

            CalculateStats(

                monthlyGroupStats);



        var monthlyEloDelta =

            historyService.GetEloDeltaBetween(

                fetchedPlayer.Player.Nickname,

                monthToPublish.StartDate,

                monthToPublish.EndDateExclusive);



        var monthEndElo =

            historyService.GetLatestEloBefore(

                fetchedPlayer.Player.Nickname,

                monthToPublish.EndDateExclusive);



        monthlyPlayers.Add(

            new MonthlyPlayerEntry

            {

                PlayerId = fetchedPlayer.Player.PlayerId,

                Name = fetchedPlayer.Player.Nickname,

                EloAtMonthEnd = monthEndElo,

                EloDelta = monthlyEloDelta,

                Matches = monthlyCalculated.Matches,

                Wins = monthlyCalculated.Wins,

                Losses = monthlyCalculated.Losses,

                WinRate = monthlyCalculated.WinRate,

                Kd = monthlyCalculated.Kd,

                Adr = monthlyCalculated.Adr,

                AverageMvps = monthlyCalculated.AverageMvps

            });

    }



    var monthlyAdvancedInputs =

        monthlyPlayers

            .Where(x =>

                x.Matches >= MinimumMonthlyGroupMatches)

            .Select(x =>

            {

                var stats =

                    monthlyGroupStatsByPlayerId[x.PlayerId];



                var matchIds =

                    stats.Items

                        .Select(item => item.Stats.MatchId)

                        .Where(matchId =>

                            !string.IsNullOrWhiteSpace(matchId))

                        .Distinct(StringComparer.OrdinalIgnoreCase)

                        .ToList();



                return new FaceitAdvancedStatsPlayerInput

                {

                    PlayerId = x.PlayerId,

                    Name = x.Name,

                    MatchIds = matchIds

                };

            })

            .ToList();



    if (monthlyAdvancedInputs.Count > 0)

    {

        Console.WriteLine();

        Console.WriteLine(

            $"🏆 Hämtar advanced stats för {monthToPublish.Label}...");



        var monthlyAdvancedStatsByPlayerId =

            await faceitAdvancedStatsService.CalculateAsync(

                monthlyAdvancedInputs,

                includeOpponentElo: true);



        // Vi behöver tillräckligt täckande matchdata för en rättvis poängberäkning.
        // För få advanced-matcher ger fel entry- och motståndarbonus.
        foreach (var input in monthlyAdvancedInputs)
        {
            if (!monthlyAdvancedStatsByPlayerId.TryGetValue(input.PlayerId, out var coverage) ||
                coverage.AnalyzedMatches < Math.Ceiling(input.MatchIds.Count * 0.70))
            {
                throw new InvalidOperationException(
                    $"Avbryter månadspris: otillräcklig advanced-statistik för {input.Name} " +
                    $"({coverage?.AnalyzedMatches ?? 0}/{input.MatchIds.Count}). " +
                    "Nästa schemakörning gör ett nytt försök.");
            }
        }

        foreach (var player in monthlyPlayers)

        {

            if (!monthlyAdvancedStatsByPlayerId.TryGetValue(

                    player.PlayerId,

                    out var advanced))

            {

                continue;

            }



            player.AdvancedMatches =

                advanced.AnalyzedMatches;



            player.EntryKillsPerMatch =

                advanced.AverageEntryKillsPerMatch;



            player.EntrySuccessPercentage =

                advanced.EntrySuccessPercentage;

            CalculateMonthlyUnderdogBonus(

                player,

                monthlyGroupStatsByPlayerId[player.PlayerId],

                advanced);

        }

    }



    foreach (var player in monthlyPlayers)

    {

        player.Score =

            CalculateMonthlyScore(

                player);

    }



    monthlyMessage =

        BuildMonthlyPlayerBoard(

            monthlyPlayers,

            monthToPublish.Label,

            MinimumMonthlyGroupMatches);

}



// --------------------------------------------------

// RANKING

// --------------------------------------------------



var rankingPlayers =

    allPlayers

        .Where(

            x => x.Matches >= MinimumGroupMatchesForRanking)

        .ToList();



var excludedPlayers =

    allPlayers

        .Where(

            x => x.Matches < MinimumGroupMatchesForRanking)

        .ToList();



foreach (var excludedPlayer in excludedPlayers)

{

    Console.WriteLine(

        $"🚫 {excludedPlayer.Name}: filtreras bort från rankingen och utmärkelser " +

        $"({excludedPlayer.Matches}/{PlayerStatsMatchLimit} gruppmatcher, " +

        $"minst {MinimumGroupMatchesForRanking} krävs).");

}



var orderedPlayers =

    rankingPlayers

        .OrderByDescending(

            x => x.Elo)

        .ToList();





static string FormatExcludedPlayers(

    IReadOnlyList<PlayerLeaderboardEntry> excludedPlayers,

    int rankingWindow)

{

    return string.Join(

        ", ",

        excludedPlayers

            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)

            .Select(

                x => $"{EscapeDiscordMarkdown(x.Name)} ({x.Matches}/{rankingWindow})"));

}




// --------------------------------------------------

// KARTSTATISTIK

// --------------------------------------------------



var mapStats =

    mapStatsService.Calculate(

        groupPlayerStats);



var mapStatsMessage =

    BuildMapStatistics(

        mapStats,

        MapStatsMatchLimit);





// --------------------------------------------------

// TILT WATCH

// --------------------------------------------------



var tiltWatchPlayer =

    orderedPlayers

        .Where(

            x => x.Matches > 0)

        .OrderByDescending(

            x => x.Losses)

        .ThenBy(

            x => x.WinRate)

        .ThenBy(

            x => x.Kd)

        .FirstOrDefault();





// --------------------------------------------------

// HUVUDTAVLA

// --------------------------------------------------



var rankingMessage =

    BuildRanking(

        orderedPlayers,

        MinimumGroupMatchesForRanking,

        PlayerStatsMatchLimit,

        excludedPlayers);



var awardsMessage =

    BuildAwards(

        allPlayers,

        ActivityDays,

        MinimumGroupMatchesForAwards,

        PlayerStatsMatchLimit);



// --------------------------------------------------

// GRISARNAS UTMÄRKELSER

// --------------------------------------------------



var returnedAwardsMessageId =

    await discordClient.PublishAwardsAsync(

        content:

            awardsMessage,

        messageId:

            awardsMessageId);



discordState.AwardsMessageId =

    returnedAwardsMessageId;



await discordStateService.SaveAsync(

    discordState);





// --------------------------------------------------

// GRISARNAS RANKING

// --------------------------------------------------



var returnedBoardMessageId =

    await discordClient.PublishBoardAsync(

        content:

            rankingMessage,

        messageId:

            boardMessageId);



discordState.BoardMessageId =

    returnedBoardMessageId;



await discordStateService.SaveAsync(

    discordState);





// --------------------------------------------------

// KARTSTATISTIK

// --------------------------------------------------



var returnedMapStatsMessageId =

    await discordClient.PublishMapStatsAsync(

        content:

            mapStatsMessage,

        messageId:

            mapStatsMessageId);



discordState.MapStatsMessageId =

    returnedMapStatsMessageId;



await discordStateService.SaveAsync(

    discordState);







// --------------------------------------------------

// TILT WATCH

// --------------------------------------------------



string? returnedTiltWatchMessageId =

    tiltWatchMessageId;



if (tiltWatchPlayer is not null)

{

    var tiltDescription =

        $"**Tiltvarning: {EscapeDiscordMarkdown(tiltWatchPlayer.Name)}**\n" +

        $"📉 **{tiltWatchPlayer.Losses} förluster på " +

        $"{tiltWatchPlayer.Matches} matcher** — " +

        $"⚠️ Ytterligare matcher kan leda till tilt.";



    returnedTiltWatchMessageId =

        await discordClient.PublishAwardWithImageAsync(

            title:

                "🧊 TILTÖVERVAKNING",

            description:

                tiltDescription,

            imagePath:

                "assets/fena.jpg",

            messageId:

                tiltWatchMessageId);



    discordState.TiltWatchMessageId =

        returnedTiltWatchMessageId;



    await discordStateService.SaveAsync(

        discordState);

}



// --------------------------------------------------

// MÅNADENS SPELARE — EGEN DISCORD-KANAL

// --------------------------------------------------



string? publishedMonthlyPlayerMonth = null;



if (monthToPublish is not null &&

    monthlyDiscordClient is not null &&

    monthlyMessage is not null)

{

    await monthlyDiscordClient.PublishMonthlyPlayerAsync(

        monthLabel:

            monthToPublish.Label,

        content:

            monthlyMessage);



    monthlyPublicationState.PublishedMonths.Add(

        monthToPublish.Key);



    monthlyPublicationState.PublishedMonths =

        monthlyPublicationState.PublishedMonths

            .Distinct(StringComparer.OrdinalIgnoreCase)

            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)

            .ToList();



    await monthlyPlayerPublicationStateService.SaveAsync(

        monthlyPublicationState);



    publishedMonthlyPlayerMonth =

        monthToPublish.Key;



    Console.WriteLine(

        $"🏆 {monthToPublish.Label} markerad som publicerad. " +

        "Den skickas inte igen på nästa körning.");

}

else if (monthlyDiscordClient is null)

{

    Console.WriteLine(

        "⚠️ MONTHLY_DISCORD_WEBHOOK_URL saknas. Månadens spelare kan inte publiceras.");

}



// --------------------------------------------------

// KLART

// --------------------------------------------------



Console.WriteLine();



Console.WriteLine(

    "✅ GRIS-tavlan är klar.");



Console.WriteLine();



Console.WriteLine(

    $"Awards ID: {returnedAwardsMessageId}");



Console.WriteLine(

    $"Board ID: {returnedBoardMessageId}");



Console.WriteLine(

    $"Map ID: {returnedMapStatsMessageId}");



Console.WriteLine(

    $"Tilt Watch ID: {returnedTiltWatchMessageId}");


Console.WriteLine(

    $"Monthly Player published: {publishedMonthlyPlayerMonth ?? "nej"}");





// --------------------------------------------------

// MÅNADSFÖNSTER + MÅNADSRATING

// --------------------------------------------------



static string GetCurrentMonthKey()

{

    var timeZone =

        GetSwedenTimeZone();



    var localNow =

        TimeZoneInfo.ConvertTime(

            DateTimeOffset.UtcNow,

            timeZone);



    return $"{localNow:yyyy-MM}";

}



static MonthWindow GetCurrentMonthWindow()

{

    var nowUtc =

        DateTimeOffset.UtcNow;



    var timeZone =

        GetSwedenTimeZone();



    var localNow =

        TimeZoneInfo.ConvertTime(

            nowUtc,

            timeZone);



    var currentMonthStartLocal =

        new DateTime(

            localNow.Year,

            localNow.Month,

            1,

            0,

            0,

            0,

            DateTimeKind.Unspecified);



    var nextMonthStartLocal =

        currentMonthStartLocal.AddMonths(1);



    var fromUtc =

        new DateTimeOffset(

            TimeZoneInfo.ConvertTimeToUtc(

                currentMonthStartLocal,

                timeZone));



    var culture =

        CultureInfo.GetCultureInfo(

            "sv-SE");



    var label =

        currentMonthStartLocal

            .ToString(

                "MMMM yyyy",

                culture)

            .ToUpper(culture);



    return new MonthWindow

    {

        Key = currentMonthStartLocal.ToString("yyyy-MM", CultureInfo.InvariantCulture),

        FromUtc = fromUtc,

        ToUtc = nowUtc,

        StartDate = DateOnly.FromDateTime(currentMonthStartLocal),

        EndDateExclusive = DateOnly.FromDateTime(nextMonthStartLocal),

        Label = label

    };

}



static FaceitStatsResponse FilterStatsToWindow(

    FaceitStatsResponse response,

    MonthWindow window)

{

    return new FaceitStatsResponse

    {

        Items = response.Items

            .Where(item =>

            {

                var finishedAt =

                    ParseMatchFinishedAt(

                        item.Stats.MatchFinishedAt);



                return finishedAt.HasValue &&

                       finishedAt.Value >= window.FromUtc &&

                       finishedAt.Value <= window.ToUtc;

            })

            .ToList()

    };

}



static DateTimeOffset? ParseMatchFinishedAt(

    long value)

{

    if (value <= 0)

        return null;



    try

    {

        // FACEIT har förekommit med både sekunder och millisekunder

        // i tidsfält. Hantera båda formaten.

        return value > 10_000_000_000

            ? DateTimeOffset.FromUnixTimeMilliseconds(value)

            : DateTimeOffset.FromUnixTimeSeconds(value);

    }

    catch (ArgumentOutOfRangeException)

    {

        return null;

    }

}



static MonthWindow GetPreviousCompletedMonthWindow(DateOnly? currentMonthStartOverride = null)

{

    var nowUtc =

        DateTimeOffset.UtcNow;



    var timeZone =

        GetSwedenTimeZone();



    var localNow =

        TimeZoneInfo.ConvertTime(

            nowUtc,

            timeZone);



    var currentMonthStartLocal =

        currentMonthStartOverride?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified)
        ?? new DateTime(localNow.Year, localNow.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);



    var previousMonthStartLocal =

        currentMonthStartLocal.AddMonths(-1);



    var fromUtc =

        new DateTimeOffset(

            TimeZoneInfo.ConvertTimeToUtc(

                previousMonthStartLocal,

                timeZone));



    var nextMonthUtc =

        new DateTimeOffset(

            TimeZoneInfo.ConvertTimeToUtc(

                currentMonthStartLocal,

                timeZone));



    var toUtc =

        nextMonthUtc.AddMilliseconds(-1);



    var culture =

        CultureInfo.GetCultureInfo(

            "sv-SE");



    var label =

        previousMonthStartLocal

            .ToString(

                "MMMM yyyy",

                culture)

            .ToUpper(culture);



    return new MonthWindow

    {

        Key = previousMonthStartLocal.ToString("yyyy-MM", CultureInfo.InvariantCulture),

        FromUtc = fromUtc,

        ToUtc = toUtc,

        StartDate = DateOnly.FromDateTime(previousMonthStartLocal),

        EndDateExclusive = DateOnly.FromDateTime(currentMonthStartLocal),

        Label = label

    };

}



static TimeZoneInfo GetSwedenTimeZone()

{

    try

    {

        return TimeZoneInfo.FindSystemTimeZoneById(

            "Europe/Stockholm");

    }

    catch (TimeZoneNotFoundException)

    {

        try

        {

            return TimeZoneInfo.FindSystemTimeZoneById(

                "W. Europe Standard Time");

        }

        catch (TimeZoneNotFoundException)

        {

            return TimeZoneInfo.Utc;

        }

    }

}



// Matcher mot starkare motstånd kan ge upp till 20 bonuspoäng.
// FACEIT ger aktuell (inte historisk) ELO för motståndarna, så jämförelsen
// med spelarens ungefärliga månads-ELO är en uppskattning.
// K/D används inte i bonusen eller i månadens poängmodell.
static void CalculateMonthlyUnderdogBonus(
    MonthlyPlayerEntry player,
    FaceitStatsResponse groupStats,
    FaceitAdvancedPlayerStats advanced)
{
    player.UnderdogBonusPoints = 0;
    player.UnderdogPerformances = 0;
    player.OpponentEloMatches = 0;

    if (!player.EloAtMonthEnd.HasValue ||
        advanced.OpponentAverageEloByMatch.Count == 0)
    {
        return;
    }

    // Mittvärdet minskar snedvridningen när spelaren har klättrat under månaden.
    var estimatedOwnElo =
        player.EloAtMonthEnd.Value - player.EloDelta.GetValueOrDefault() / 2.0;

    // Jämför även med spelarens egen månads-ADR så att en bra match
    // bedöms i relation till spelarens normala nivå, utan K/D-krav.
    var referenceAdr =
        Math.Max(player.Adr, 1.0);

    var seenMatchIds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    double totalImpact = 0;

    foreach (var item in groupStats.Items)
    {
        var match = item.Stats;

        if (string.IsNullOrWhiteSpace(match.MatchId) ||
            !seenMatchIds.Add(match.MatchId) ||
            !advanced.OpponentAverageEloByMatch.TryGetValue(
                match.MatchId,
                out var opponentElo))
        {
            continue;
        }

        player.OpponentEloMatches++;

        var eloDifference = opponentElo - estimatedOwnElo;

        // Motståndet måste ligga minst 100 ELO högre i genomsnitt.
        if (eloDifference < 100)
        {
            continue;
        }

        var adr = ToDouble(match.Adr);
        var relativeAdr = adr / referenceAdr;

        // Minst 75 ADR och minst 90 % av spelarens egen månadsnivå.
        // Inga krav på K/D, kills eller deaths.
        if (adr < 75 || relativeAdr < 0.90)
        {
            continue;
        }

        player.UnderdogPerformances++;

        // Svårare motstånd ger större utdelning, upp till +400 ELO.
        var difficulty =
            0.25 + 0.75 * NormalizeAbsolute(
                eloDifference,
                passiveValue: 100,
                aggressiveValue: 400);

        // Belönar både hög ADR och att prestera över sin vanliga nivå.
        var performance =
            0.20 + 0.80 * (
                NormalizeAbsolute(adr, 75, 110) * 0.55 +
                NormalizeAbsolute(relativeAdr, 0.90, 1.30) * 0.45);

        totalImpact += difficulty * performance;
    }

    if (player.UnderdogPerformances == 0)
    {
        return;
    }

    // Enstaka lyckträffar får inte dominera en hel månads ranking.
    var sampleFactor =
        Math.Min(1.0, player.UnderdogPerformances / 8.0);

    var meanImpact =
        totalImpact / player.UnderdogPerformances;

    player.UnderdogBonusPoints =
        Math.Round(
            Math.Clamp(20 * meanImpact * sampleFactor, 0, 20),
            1,
            MidpointRounding.AwayFromZero);
}


static double CalculateMonthlyScore(
    MonthlyPlayerEntry player)
{
    if (player.Matches == 0)
        return 0;

    var adrScore =
        NormalizeAbsolute(player.Adr, 55, 100);

    var winRateScore =
        NormalizeAbsolute(player.WinRate, 35, 70);

    // 0 ELO ger 40 % på denna del, +150 ger max och -100 ger noll.
    var eloFormScore =
        player.EloDelta.HasValue
            ? NormalizeAbsolute(player.EloDelta.Value, -100, 150)
            : 0.4;

    var entryImpactScore = 0.5;

    if (player.AdvancedMatches > 0)
    {
        var entrySuccessScore =
            NormalizeAbsolute(player.EntrySuccessPercentage, 25, 60);

        var entryKillsScore =
            NormalizeAbsolute(player.EntryKillsPerMatch, 0.5, 2.5);

        entryImpactScore =
            entrySuccessScore * 0.70 + entryKillsScore * 0.30;
    }

    // 80 baspoäng + högst 20 bonuspoäng mot starkare motstånd.
    // K/D syns fortfarande i Discord men påverkar inte poängen.
    return Math.Round(
        adrScore * 20 +
        winRateScore * 15 +
        eloFormScore * 35 +
        entryImpactScore * 10 +
        player.UnderdogBonusPoints,
        1,
        MidpointRounding.AwayFromZero);
}

static string BuildMonthlyPlayerBoard(
    IReadOnlyList<MonthlyPlayerEntry> players,
    string monthLabel,
    int minimumMatches)
{
    var sb = new StringBuilder();

    var eligible = players
        .Where(x => x.Matches >= minimumMatches)
        .OrderByDescending(x => x.Score)
        .ThenByDescending(x => x.Matches)
        .ThenByDescending(x => x.Adr)
        .ToList();

    if (eligible.Count == 0)
    {
        sb.AppendLine("⭐ ━━━━━━━━━━━━━━━━━ ⭐");
        sb.AppendLine("### 🏆 INGEN VINNARE");
        sb.AppendLine("⭐ ━━━━━━━━━━━━━━━━━ ⭐");
        sb.AppendLine();
        sb.AppendLine($"Ingen nådde {minimumMatches} gruppmatcher under {monthLabel.ToLowerInvariant()}.");
        sb.AppendLine();
        sb.AppendLine("*Ingen spelare utses den här månaden.*");
        return sb.ToString();
    }

    var winner = eligible[0];
    sb.AppendLine("⭐ ━━━━━━━━━━━━━━━━━ ⭐");
    sb.AppendLine($"### 🏆 {EscapeDiscordMarkdown(winner.Name)} 🏆");
    sb.AppendLine("⭐ ━━━━━━━━━━━━━━━━━ ⭐");
    sb.AppendLine();

    // All befintlig statistik och poängmodell behålls.
    sb.AppendLine(
        $"📊 **{winner.Matches} gruppmatcher** • " +
        $"{winner.Wins}V-{winner.Losses}F • 🏆 {winner.WinRate:0}% vinst");
    sb.AppendLine(
        $"⚔️ {winner.Kd:0.00} K/D • " +
        $"💥 {winner.Adr:0.0} ADR • " +
        $"⭐ {winner.AverageMvps:0.00} MVP/match");

    var eloText = winner.EloAtMonthEnd.HasValue
        ? $"{winner.EloAtMonthEnd.Value} ELO • {FormatMonthlyEloDelta(winner.EloDelta)}"
        : FormatMonthlyEloDelta(winner.EloDelta);
    sb.AppendLine(
        $"📈 {eloText} • " +
        $"🚪 {winner.EntryKillsPerMatch:0.0} entry kills/m • " +
        $"✅ {winner.EntrySuccessPercentage:0}% entry success");
    sb.AppendLine();
    sb.AppendLine(
        $"💪 **Mot högre ELO:** {winner.UnderdogPerformances} starka matcher " +
        $"• +{winner.UnderdogBonusPoints:0.0} bonuspoäng " +
        $"({winner.OpponentEloMatches}/{winner.Matches} matcher med ELO-data)");
    sb.AppendLine();
    sb.AppendLine($"### ⭐ Månadsrating: {winner.Score:0.0}/100 ⭐");
    sb.AppendLine();
    sb.AppendLine("👑 **Grisjuryns hyllning**");
    sb.AppendLine($"*{PickMonthlyWinnerComment(winner.Name, winner.EloDelta)}*");

    // Chrille hyllas fortfarande som vinnare men får dessutom sin separata specialroast.
    if (IsChrillebille(winner.Name))
    {
        sb.AppendLine();
        sb.AppendLine("🤡 **Specialgranskning av chrillebille**");
        sb.AppendLine($"*{PickMonthlyChrilleComment()}*");
    }

    if (eligible.Count > 1)
    {
        var runnerUp = eligible[1];
        sb.AppendLine();
        sb.AppendLine($"🥈 **{EscapeDiscordMarkdown(runnerUp.Name)}** — {runnerUp.Score:0.0}/100");
        sb.AppendLine(
            $"📊 {runnerUp.Matches} gruppmatcher • {runnerUp.WinRate:0}% WR • " +
            $"💥 {runnerUp.Adr:0.0} ADR • 📈 {FormatMonthlyEloDelta(runnerUp.EloDelta)}");
        sb.AppendLine($"*{(IsChrillebille(runnerUp.Name) ? PickMonthlyChrilleComment() : PickMonthlyRunnerUpComment(runnerUp.Name))}*");
    }

    if (eligible.Count > 2)
    {
        var third = eligible[2];
        sb.AppendLine();
        sb.AppendLine($"🥉 **{EscapeDiscordMarkdown(third.Name)}** — {third.Score:0.0}/100");
        sb.AppendLine(
            $"📊 {third.Matches} gruppmatcher • {third.WinRate:0}% WR • " +
            $"💥 {third.Adr:0.0} ADR • 📈 {FormatMonthlyEloDelta(third.EloDelta)}");
        sb.AppendLine($"*{(IsChrillebille(third.Name) ? PickMonthlyChrilleComment() : PickMonthlyThirdComment(third.Name))}*");
    }

    sb.AppendLine();
    sb.AppendLine(
        "*Rating: 35p ELO-klättring • 20p ADR • 15p vinst • 10p entry-impact • upp till 20p mot högre ELO. K/D påverkar inte poängen.*");
    sb.AppendLine(
        "*Mot högre ELO: minst +100 i motståndarlagets snitt samt 75 ADR och minst 90% av din månads-ADR. Åtta starka matcher ger full möjlig effekt.*");
    sb.AppendLine(
        "*Motståndar-ELO är aktuell ELO (uppskattning, inte historisk match-ELO). Entry-impact: 70% entry success, 30% entry kills/match.*");
    sb.AppendLine($"*Minst {minimumMatches} gruppmatcher krävs. Nuvarande ELO ger inga bonuspoäng i sig.*");
    sb.AppendLine();
    sb.AppendLine("*🤖 Kommentarerna är förskrivna: personliga hyllningar eller slumpmässigt valda texter.*");
    sb.AppendLine("🐷 *Grisjuryn har talat. Beslutet kan inte överklagas.*");

    return sb.ToString();
}

// Kommentarpoolerna är statiska författade texter: ingen AI-tjänst anropas vid körning.
// Slumpningen sker bara när månadens meddelande byggs för publicering.
static bool IsChrillebille(string name) =>
    string.Equals(name, "chrillebille", StringComparison.OrdinalIgnoreCase);

static string PickMonthlyComment(string[] comments, string name) =>
    comments[Random.Shared.Next(comments.Length)]
        .Replace("{player}", EscapeDiscordMarkdown(name), StringComparison.Ordinal);

// Personliga vinnarkommentarer för grisarna, oberoende av ELO-utvecklingen.
// Matcha både smeknamn och faktiska FACEIT-nick utan hänsyn till versaler.
static string? GetMonthlyPersonalWinnerComment(string name) =>
    name.ToLowerInvariant() switch
    {
        "starscream" or "-starscream" =>
            "När han inte dricker öl och dominerar pubquizen på Hudiks lokala hak, dominerar han på FACEIT. En man med många talanger.",
        "bossen" or "bossen-_-" =>
            "Precis som ett fint vin blir BOSSEN bara bättre med åren. Åldern är uppenbarligen en konkurrensfördel.",
        "chrille" or "chrillebille" =>
            "Mannen som skrev algoritmen vinner enligt algoritmen. Fullständigt transparent och absolut inte riggat.",
        "roevklo" =>
            "Mellan fisketurer och strategiska tupplurar har han tydligen hunnit bli månadens bästa spelare.",
        "raveleif" =>
            "Gnarpsnet-LANets okrönte konung visar att gammal LAN-rutin fortfarande levererar.",
        "fenuh" or "fen0h" =>
            "Day of Defeat-veteranen visar att gammal krigserfarenhet fortfarande betalar sig på FACEIT.",
        "ibban" or "ibbann" =>
            "Även känd som Johan ”Sins” bland damerna. Levererar uppenbarligen imponerande siffror även på servern.",
        "smile" or "-__smile__-" or "-_smile_-" =>
            "Mannen som myntade uttrycket ”Grisen” efter att ha terroriserat motståndarna med autosnipern. Nu står självaste urgrisen högst upp på pallen.",
        "hebbe" or "hebben8or" =>
            "Bajare i hjärtat och vinnare på servern. Äntligen en tabell där det blir förstaplats.",
        "dillicious" =>
            "WoW-proffs, mästerfiskare och knivspecialist. Oavsett om det är fisk eller motståndare så får han napp.",
        "frode" or "frodefrode3" =>
            "Mage i Azeroth, ölentusiast på fritiden och kommunens stolthet. Nu även månadens spelare.",
        "fresta" =>
            "The ultimate solo grinder. Tio matcher i rad, mentalt sammanbrott runt hörnet – men knappen för nästa match är redan tryckt.",
        "vicyo" =>
            "En riktig legend. Behöver ingen närmare presentation, resultaten talar för sig själva.",
        _ => null
    };

// Vinnarkommentaren måste stämma med månadens faktiska ELO-utveckling.
// Varje ELO-läge har 12 möjliga hyllningar så variationen inte försvinner.
// Okänd ELO-förändring använder neutrala kommentarer och blir aldrig en påstådd klättring.
static string PickMonthlyWinnerComment(string name, int? eloDelta)
{
    var personalComment = GetMonthlyPersonalWinnerComment(name);
    if (personalComment is not null)
        return personalComment;

    string[] bigClimbComments =
    {
        "👑 En månad, en kung, en jävla massa ELO. {player} har visat var skåpet ska stå. Resten får börja träna.",
        "🚀 {player} har inte spelat FACEIT den här månaden. Han har bedrivit organiserad ELO-insamling.",
        "🐐 Vissa spelar för att vinna. {player} har dessutom klättrat rakt upp på ELO-stegen.",
        "🔥 {player} har gjort månaden till en enda lång klättring. Resten får försöka hänga med.",
        "💪 Det snackades mycket i Discord. {player} lät ELO-kurvan sköta snacket. Kungligt.",
        "🦍 Det finns grisar, och så finns det {player}. En helt annan ELO-viktklass efter den här månaden.",
        "📈 {player}s ELO-kurva ser ut som en börsraket. Resten av servern borde investera i aim-träning.",
        "🎯 Medan andra letade ursäkter letade {player} efter nästa ELO-vinst. Respekt.",
        "🏆 Grisjuryn har granskat klättringen. Det finns inget att diskutera. {player} är månadens etta.",
        "🐷 En sann gris klagar inte på matchmaking. {player} har klättrat förbi den.",
        "💀 När {player} öppnar FACEIT är det ELO-poängen som får börja springa.",
        "⭐ En klättring som kommer gå till grishistorien. {player} har satt ribban. Resten får försöka nå upp."
    };

    string[] steadyClimbComments =
    {
        "👑 {player} tog månadens krona med prestationerna på servern. En värdig kung av grisarna.",
        "🐐 Vissa jagar snygga siffror. {player} levererade den bästa helheten. Kungligt.",
        "🔥 Det behövdes inga rekordkurvor. {player} var helt enkelt månadens starkaste gris.",
        "💪 Det snackades mycket i Discord. {player} lät statistiken sköta snacket. Respekt.",
        "🦍 Det finns grisar, och så finns det {player}. En helt annan viktklass den här månaden.",
        "🎯 Det är inte en enda siffra som vinner priset. {player} satte ihop en hel månad av klass.",
        "🏆 Grisjuryn har granskat siffrorna. Det finns inget att diskutera. {player} är månadens etta.",
        "🐷 Månadens tron kräver mer än tur. {player} gjorde jobbet när det gällde.",
        "⭐ {player} har satt ribban för nästa månad. Resten får försöka nå upp.",
        "🚀 Ingen behövde gissa vem som levererade. {player} lät resultaten tala.",
        "👑 Många ville ha kronan, men bara {player} hade månaden som krävdes.",
        "💥 Match efter match visade {player} varför månadens titel landade just här."
    };

    string[] negativeEloComments =
    {
        "👑 ELO-kurvan gick åt fel håll, men {player} vann ändå månadens spelare på sina prestationer. Respekt.",
        "🐐 Minus i ELO, plus i grisjuryns protokoll. {player} levererade när det gällde.",
        "🔥 Alla månader går inte uppåt på FACEIT. Ändå var {player} månadens starkaste gris.",
        "💪 ELO-siffran berättar inte hela historien. {player} visade det bättre än någon annan.",
        "🎯 Trots en tuff ELO-månad gick det inte att blunda för {player}s spel. Välförtjänt krona.",
        "🏆 Grisjuryn tittade på hela månaden, inte bara ELO-kurvan. {player} tog hem titeln.",
        "🐷 ELO kan försvinna. Klass består. Den här månaden tillhörde {player}.",
        "⭐ Motgång i ELO-tabellen stoppade inte {player} från att toppa månadsrankingen.",
        "💥 Månadens spelare handlar om mer än ELO. {player} levererade beviset.",
        "👑 Kronan sitter där den ska. {player} visade att även en tung ELO-månad kan innehålla stor CS.",
        "🦍 När ELO inte ville samarbeta lät {player} resten av statistiken tala. Kungligt.",
        "🚀 Den här månaden var ingen ELO-raket, men {player} var ändå grisarnas nummer ett."
    };

    var comments = eloDelta switch
    {
        >= 100 => bigClimbComments,
        < 0 => negativeEloComments,
        _ => steadyClimbComments // 0–99 eller saknad ELO-historik.
    };

    return PickMonthlyComment(comments, name);
}

static string PickMonthlyRunnerUpComment(string name)
{
    string[] comments =
    {
        "🥈 Så nära guldet att det nästan är imponerande. Nästan.",
        "💀 En hel månad av slit för att bli första förloraren. Respekt ändå.",
        "🪑 Samma utsikt som vinnaren, men utan pokal.",
        "📉 Silver är bara guld för folk med lite lägre ambitioner.",
        "🥲 Hade det funnits pris för nästan hade {player} varit världsmästare.",
        "🎯 {player} var en bra månad ifrån att ha en riktigt bra månad.",
        "🐌 {player} jagade förstaplatsen hela månaden. Synd att den sprang snabbare.",
        "🧻 Andraplatsen: tillräckligt bra för att synas, för dålig för att firas.",
        "🚑 Grisjuryn rekommenderar vila efter denna massiva besvikelse.",
        "🤏 Det var nära. Men nära räknas bara i hästskor och dåliga ursäkter.",
        "🪞 Titta dig i spegeln, {player}. Där ser du någon som nästan vann.",
        "📊 Statistiken visar att {player} var bättre än nästan alla. Tyvärr inte den enda som räknades."
    };
    return PickMonthlyComment(comments, name);
}

static string PickMonthlyThirdComment(string name)
{
    string[] comments =
    {
        "🥉 Brons! En medalj för att åtminstone inte vara helt värdelös.",
        "🐷 Någon måste ju fylla ut pallen. Tack för din insats, {player}.",
        "💀 Tredje bäst. Det låter bättre om man inte berättar hur många som deltog.",
        "🪑 {player} är officiellt bäst av dem som inte ens var nära att vinna.",
        "📉 Bronsmedaljen är ett fint sätt att säga att två personer var bättre.",
        "🧻 Grattis till tredjeplatsen! Pokalen ligger i soporna bakom Discord-servern.",
        "🥲 {player} kom, såg och blev trea. Vilken otrolig saga.",
        "🎮 En hel månad av Counter-Strike och belöningen blev ett deltagardiplom i metall.",
        "🐌 {player} tog sig upp på pallen. Resten av pallen önskar att det inte hänt.",
        "💩 Tredjeplatsen går till {player}. Någon måste ju representera medelmåttigheten.",
        "🏅 Brons är också en medalj. Det är viktigt att {player} fortsätter intala sig det.",
        "🤡 {player} är bland de tre bästa grisarna. Tyvärr den tredje."
    };
    return PickMonthlyComment(comments, name);
}

static string PickMonthlyChrilleComment()
{
    string[] comments =
    {
        "🚨 Botens utvecklare har placerat sig på pallen. En oberoende utredning har inletts.",
        "💻 chrillebille har lagt fler timmar på algoritmen än på sin aim. Det märks.",
        "⚖️ Grisjuryn hävdar att poängsystemet är rättvist. Källa: chrillebille.",
        "🔧 chrillebille kunde inte vinna på servern, så han försökte vinna i Visual Studio.",
        "🧮 Efter en noggrann genomgång har chrillebille konstaterat att algoritmen fungerar. Märkligt nog.",
        "🐷 Det är inte fusk om man själv har skrivit reglerna. /chrillebille",
        "🚨 FACEIT har inga synpunkter. GitHub har däremot begärt att få granska senaste committen.",
        "💰 Vi kan bekräfta att chrillebille inte har mutat juryn. Juryn är nämligen också chrillebille.",
        "🖥️ En stark prestation av chrillebille. Kodgranskning är fortfarande under behandling.",
        "👀 Botens skapare på pallen? Vilket otroligt sammanträffande. Verkligen.",
        "🔄 chrillebille har gjort 14 ändringar i poängsystemet. Alla helt orelaterade till hans placering.",
        "🏛️ Grisarnas disciplinnämnd har godkänt resultatet. Ordförande: chrillebille."
    };
    return PickMonthlyComment(comments, "chrillebille");
}

static string FormatMonthlyEloDelta(

    int? delta)

{

    if (!delta.HasValue)

        return "ELO-form saknas";



    if (delta.Value > 0)

        return $"+{delta.Value} ELO";



    if (delta.Value < 0)

        return $"{delta.Value} ELO";



    return "0 ELO";

}



// --------------------------------------------------

// SENASTE X MATCHER

// --------------------------------------------------



static FaceitStatsResponse TakeFirstMatches(

    FaceitStatsResponse response,

    int count)

{

    return new FaceitStatsResponse

    {

        Items =

            response.Items

                .Take(count)

                .ToList()

    };

}





// --------------------------------------------------

// SPELARSTATISTIK

// --------------------------------------------------



static CalculatedStats CalculateStats(

    FaceitStatsResponse response)

{

    var matches =

        response.Items

            .Select(x => x.Stats)

            .ToList();



    if (matches.Count == 0)

    {

        return new CalculatedStats();

    }



    var wins =

        matches.Count(

            x => x.Result == "1");



    var losses =

        matches.Count - wins;



    var kills =

        matches.Sum(

            x => ToInt(x.Kills));



    var deaths =

        matches.Sum(

            x => ToInt(x.Deaths));



    var rounds =

        matches.Sum(

            x => ToInt(x.Rounds));



    var headshots =

        matches.Sum(

            x => ToInt(x.Headshots));



    var mvps =

        matches.Sum(

            x => ToInt(x.Mvps));



    var tripleKills =

        matches.Sum(

            x => ToInt(x.TripleKills));



    var quadroKills =

        matches.Sum(

            x => ToInt(x.QuadroKills));



    var pentaKills =

        matches.Sum(

            x => ToInt(x.PentaKills));



    var averageKills =

        (double)kills /

        matches.Count;



    var averageMvps =

        (double)mvps /

        matches.Count;



    var kd =

        deaths == 0

            ? kills

            : (double)kills /

              deaths;



    var kr =

        rounds == 0

            ? 0

            : (double)kills /

              rounds;



    var headshotPercentage =

        kills == 0

            ? 0

            : (double)headshots /

              kills * 100;



    var adr =

        matches.Average(

            x => ToDouble(x.Adr));



    var winRate =

        (double)wins /

        matches.Count * 100;



    var streak =

        CalculateStreak(

            matches);



    return new CalculatedStats

    {

        Matches =

            matches.Count,



        Wins =

            wins,



        Losses =

            losses,



        TotalKills =

            kills,



        TotalMvps =

            mvps,



        AverageMvps =

            averageMvps,



        WinRate =

            winRate,



        Kd =

            kd,



        Kr =

            kr,



        AverageKills =

            averageKills,



        Adr =

            adr,



        HeadshotPercentage =

            headshotPercentage,



        Streak =

            streak,



        TripleKills =

            tripleKills,



        QuadroKills =

            quadroKills,



        PentaKills =

            pentaKills

    };

}



static int CalculateStreak(

    IReadOnlyList<FaceitMatchStats> matches)

{

    if (matches.Count == 0)

        return 0;



    var firstResult =

        matches[0].Result;



    var count =

        0;



    foreach (var match in matches)

    {

        if (match.Result != firstResult)

            break;



        count++;

    }



    return firstResult == "1"

        ? count

        : -count;

}





// --------------------------------------------------

// POWER RANKING

// --------------------------------------------------



static string BuildRanking(
    IReadOnlyList<PlayerLeaderboardEntry> players,
    int minimumGroupMatches,
    int rankingWindow,
    IReadOnlyList<PlayerLeaderboardEntry> excludedPlayers)
{
    var sb = new StringBuilder();

    if (players.Count == 0)
    {
        sb.AppendLine(
            $"Ingen spelare har minst {minimumGroupMatches} gruppmatcher " +
            $"bland sina senaste {rankingWindow} FACEIT-matcher.");

        if (excludedPlayers.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(
                $"🚫 **Ej med i rankingen:** " +
                $"{FormatExcludedPlayers(excludedPlayers, rankingWindow)}");
        }

        sb.AppendLine();
        sb.AppendLine(
            $"🕐 Uppdaterad <t:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:R>");

        return sb.ToString();
    }

    sb.AppendLine(
        "*📊 V-F (gruppmatcher) • ⚔️ K/D • 💥 ADR • 🎯 HS • 🆚 motst. snitt-ELO (nu)*");

    sb.AppendLine(
        "*🚪 entry kills/m • ⚡ entrydueller/m • ✅ entry-vinst% • 🧠 clutch 1v1/1v2*");

    sb.AppendLine(
        "*🎭 Spelstil: 🦍 först in • 🔥 aggressiv • ⚖️ balanserad • 🐢 försiktig • 🐔 bakåt*");

    sb.AppendLine(
        $"*🐔 Kycklingindex: 75% hur ofta du går först + 25% hur många entrydueller du tar. Låg = mer gas. Minst {minimumGroupMatches}/{rankingWindow} gruppmatcher.*");

    sb.AppendLine(
        "*⚠️ x/y adv = advanced stats hämtade för x av y gruppmatcher.*");

    sb.AppendLine();

    for (var i = 0; i < players.Count; i++)
    {
        var player = players[i];
        var displayName = EscapeDiscordMarkdown(player.Name);

        var medal = i switch
        {
            0 => "🥇",
            1 => "🥈",
            2 => "🥉",
            _ => "🔹"
        };

        sb.AppendLine(
            $"{medal} **{displayName}** • " +
            $"LVL {player.Level} • **{player.Elo} ELO**" +
            $"{FormatEloDelta(player.EloDelta7Days)}" +
            $"{FormatOpponentElo(player.AverageOpponentElo)}");

        sb.AppendLine(
            $"> 📊 {player.Wins}V-{player.Losses}F ({player.Matches}) • " +
            $"{player.WinRate:0}% • " +
            $"⚔️{player.Kd:0.00} • " +
            $"💥{player.Adr:0.0} • " +
            $"🎯{player.HeadshotPercentage:0}%" +
            $"{FormatStreak(player.Streak)}");

        if (player.AdvancedMatches > 0)
        {
            sb.AppendLine(
                $"> 🚪{player.EntryKillsPerMatch:0.0}/m • " +
                $"⚡{player.EntryAttemptsPerMatch:0.0}/m • " +
                $"✅{player.EntrySuccessPercentage:0}% • " +
                $"🧠{FormatClutch(player)} • " +
                $"{FormatPlayStyle(player)}" +
                $"{FormatAdvancedCoverage(player)}");
        }
        else
        {
            sb.AppendLine(
                "> 🧠 Adv. stats saknas.");
        }

        sb.AppendLine();
    }

    if (excludedPlayers.Count > 0)
    {
        sb.AppendLine(
            $"🚫 **Ej med:** {FormatExcludedPlayers(excludedPlayers, rankingWindow)} " +
            $"— minst {minimumGroupMatches} gruppmatcher krävs.");
    }

    return sb.ToString();
}


static string BuildAwards(
    IReadOnlyList<PlayerLeaderboardEntry> allPlayers,
    int activityDays,
    int minimumGroupMatchesForAwards,
    int rankingWindow)
{
    var sb = new StringBuilder();

    var awardPlayers = allPlayers
        .Where(x => x.Matches >= minimumGroupMatchesForAwards)
        .ToList();

    var awardIneligiblePlayers = allPlayers
        .Where(x => x.Matches < minimumGroupMatchesForAwards)
        .ToList();

    if (awardPlayers.Count == 0)
    {
        sb.AppendLine(
            $"*Ingen spelare har minst {minimumGroupMatchesForAwards} gruppmatcher, " +
            "så inga utmärkelser delas ut ännu.*");
        sb.AppendLine();
    }
    else
    {
        var eloKing = awardPlayers.MaxBy(x => x.Elo)!;
        var bestKd = awardPlayers.MaxBy(x => x.Kd)!;
        var bestWinRate = awardPlayers.MaxBy(x => x.WinRate)!;
        var aimKing = awardPlayers.MaxBy(x => x.HeadshotPercentage)!;
        var fragMachine = awardPlayers.MaxBy(x => x.AverageKills)!;
        var damageDealer = awardPlayers.MaxBy(x => x.Adr)!;
        var lowestAdr = awardPlayers.MinBy(x => x.Adr)!;
        var mvpFarmer = awardPlayers.MaxBy(x => x.AverageMvps)!;
        var lowestHs = awardPlayers.MinBy(x => x.HeadshotPercentage)!;
        var lowestMvps = awardPlayers.MinBy(x => x.AverageMvps)!;
        var lowestWinRate = awardPlayers.MinBy(x => x.WinRate)!;
        var lowestElo = awardPlayers.MinBy(x => x.Elo)!;

        var hottest = awardPlayers
            .Where(x => x.Streak >= 2)
            .OrderByDescending(x => x.Streak)
            .FirstOrDefault();

        var playersWithHistory = awardPlayers
            .Where(x => x.EloDelta7Days.HasValue)
            .ToList();

        var stonks = playersWithHistory
            .OrderByDescending(x => x.EloDelta7Days)
            .FirstOrDefault();

        var eloDonator = playersWithHistory
            .OrderBy(x => x.EloDelta7Days)
            .FirstOrDefault();

        var mostActive = awardPlayers
            .OrderByDescending(x => x.ActivityMatches)
            .First();

        var leastActive = awardPlayers
            .OrderBy(x => x.ActivityMatches)
            .First();

        AppendAward(
            sb,
            "👑",
            "GRÄDDHYLLAN",
            $"{EscapeDiscordMarkdown(eloKing.Name)} — {eloKing.Elo} ELO");

        AppendAward(
            sb,
            "⚔️",
            "SLAKTAREN",
            $"{EscapeDiscordMarkdown(bestKd.Name)} — {bestKd.Kd:0.00} K/D");

        AppendAward(
            sb,
            "📈",
            "GRÄSMATTAN",
            $"{EscapeDiscordMarkdown(bestWinRate.Name)} — {bestWinRate.WinRate:0}% vinst");

        AppendAward(
            sb,
            "🎯",
            "PANNBENSKIRURGEN",
            $"{EscapeDiscordMarkdown(aimKing.Name)} — {aimKing.HeadshotPercentage:0}% HS");

        AppendAward(
            sb,
            "💣",
            "FRAGMASKINEN",
            $"{EscapeDiscordMarkdown(fragMachine.Name)} — {fragMachine.AverageKills:0.0} kills/match");

        AppendAward(
            sb,
            "💥",
            "MÖRBULTAREN",
            $"{EscapeDiscordMarkdown(damageDealer.Name)} — {damageDealer.Adr:0.0} ADR");

        AppendAward(
            sb,
            "⭐",
            "MVP BONDEN",
            $"{EscapeDiscordMarkdown(mvpFarmer.Name)} — {mvpFarmer.AverageMvps:0.00} MVP/match");

        if (stonks is not null && stonks.EloDelta7Days > 0)
        {
            AppendAward(
                sb,
                "🚀",
                "ELO-RAKETEN",
                $"{EscapeDiscordMarkdown(stonks.Name)} — +{stonks.EloDelta7Days} ELO");
        }

        if (eloDonator is not null && eloDonator.EloDelta7Days < 0)
        {
            AppendAward(
                sb,
                "📉",
                "ELO DONATORN",
                $"{EscapeDiscordMarkdown(eloDonator.Name)} — {eloDonator.EloDelta7Days} ELO");
        }

        if (hottest is not null)
        {
            AppendAward(
                sb,
                "🔥",
                "GLÖDHET",
                $"{EscapeDiscordMarkdown(hottest.Name)} — {hottest.Streak} raka vinster");
        }

        AppendAward(
            sb,
            "🦟",
            "MYGGBETTET",
            $"{EscapeDiscordMarkdown(lowestAdr.Name)} — {lowestAdr.Adr:0.0} ADR");

        AppendAward(
            sb,
            "🙈",
            "LÅG HS%",
            $"{EscapeDiscordMarkdown(lowestHs.Name)} — {lowestHs.HeadshotPercentage:0}% HS");

        AppendAward(
            sb,
            "😴",
            "MVP ALLERGI",
            $"{EscapeDiscordMarkdown(lowestMvps.Name)} — {lowestMvps.AverageMvps:0.00} MVP/match");

        AppendAward(
            sb,
            "🚨",
            "FORMKRIS",
            $"{EscapeDiscordMarkdown(lowestWinRate.Name)} — {lowestWinRate.WinRate:0}% vinst");

        AppendAward(
            sb,
            "🚓",
            "UNDER UTREDNING",
            $"{EscapeDiscordMarkdown(lowestElo.Name)} — {lowestElo.Elo} ELO");

        AppendAward(
            sb,
            "🎮",
            "ARBETSLÖSA KRIGAREN",
            $"{EscapeDiscordMarkdown(mostActive.Name)} — " +
            $"{mostActive.ActivityMatches} matcher senaste {activityDays} dagarna");

        AppendAward(
            sb,
            "🛋️",
            "SOFFGENERALEN",
            $"{EscapeDiscordMarkdown(leastActive.Name)} — " +
            $"{leastActive.ActivityMatches} matcher senaste {activityDays} dagarna");

        var advancedAwardPlayers =
            awardPlayers
                .Where(x =>
                    x.AdvancedMatches >= minimumGroupMatchesForAwards)
                .ToList();

        if (advancedAwardPlayers.Count > 0)
        {
            var firstIn =
                advancedAwardPlayers
                    .MaxBy(x => x.EntryAttemptsPerMatch)!;

            var doorKicker =
                advancedAwardPlayers
                    .MaxBy(x => x.EntryKillsPerMatch)!;

            var bestAssistant =
                advancedAwardPlayers
                    .MaxBy(x => x.AssistsPerMatch)!;

            var pistolPig =
                advancedAwardPlayers
                    .MaxBy(x => x.PistolKillsPerMatch)!;

            var awpPig =
                advancedAwardPlayers
                    .MaxBy(x => x.SniperKillsPerMatch)!;

            var doorMat =
                advancedAwardPlayers
                    .MaxBy(x =>
                        x.EntryAttemptsPerMatch -
                        x.EntryKillsPerMatch)!;

            var utilitySpammer =
                advancedAwardPlayers
                    .MaxBy(x => x.UtilityUsagePerRound)!;

            var utilityAllergy =
                advancedAwardPlayers
                    .MinBy(x => x.UtilityUsagePerRound)!;

            var oneVsOneCandidates =
                advancedAwardPlayers
                    .Where(x =>
                        x.OneVsOneAttempts >= 3 &&
                        x.OneVsOneWinPercentage.HasValue)
                    .ToList();

            var oneVsOneKing =
                oneVsOneCandidates
                    .MaxBy(x => x.OneVsOneWinPercentage);

            var entrySuccessCandidates =
                advancedAwardPlayers
                    .Where(x => x.TotalEntryAttempts >= 5)
                    .ToList();

            var duelKing =
                entrySuccessCandidates
                    .MaxBy(x => x.EntrySuccessPercentage);

            var clutchCandidates =
                advancedAwardPlayers
                    .Where(x =>
                        x.ClutchAttempts >= 2 &&
                        x.ClutchWinPercentage.HasValue)
                    .ToList();

            var clutchKing =
                clutchCandidates
                    .MaxBy(x => x.ClutchWinPercentage);

            var grenadeMaster =
                advancedAwardPlayers
                    .MaxBy(x => x.UtilityDamagePerRound)!;

            var flashMaster =
                advancedAwardPlayers
                    .MaxBy(x => x.EnemiesFlashedPerRound)!;

            var backlineOperator =
                advancedAwardPlayers
                    .Where(x => x.CowardiceIndex.HasValue)
                    .MaxBy(x => x.CowardiceIndex);

            AppendAward(
                sb,
                "🦍",
                "FÖRST IN SIST UT",
                $"{EscapeDiscordMarkdown(firstIn.Name)} — " +
                $"{firstIn.EntryAttemptsPerMatch:0.00} entrydueller/match");

            AppendAward(
                sb,
                "🚪",
                "ENTRY MASKINEN",
                $"{EscapeDiscordMarkdown(doorKicker.Name)} — " +
                $"{doorKicker.EntryKillsPerMatch:0.00} entry kills/match");

            AppendAward(
                sb,
                "🤝",
                "SERVITÖREN",
                $"{EscapeDiscordMarkdown(bestAssistant.Name)} — " +
                $"{bestAssistant.AssistsPerMatch:0.00} assists/match");

            AppendAward(
                sb,
                "🔫",
                "PISTOLGRISEN",
                $"{EscapeDiscordMarkdown(pistolPig.Name)} — " +
                $"{pistolPig.PistolKillsPerMatch:0.00} pistol kills/match");

            AppendAward(
                sb,
                "🔭",
                "AWP-GRISEN",
                $"{EscapeDiscordMarkdown(awpPig.Name)} — " +
                $"{awpPig.SniperKillsPerMatch:0.00} sniper kills/match");

            AppendAward(
                sb,
                "🪦",
                "KAMIKAZE",
                $"{EscapeDiscordMarkdown(doorMat.Name)} — " +
                $"{doorMat.EntryAttemptsPerMatch - doorMat.EntryKillsPerMatch:0.00} " +
                "förlorade entrydueller/match");

            AppendAward(
                sb,
                "🧨",
                "NADESPAMMAREN",
                $"{EscapeDiscordMarkdown(utilitySpammer.Name)} — " +
                $"{utilitySpammer.UtilityUsagePerRound:0.00} utility/runda");

            AppendAward(
                sb,
                "🙈",
                "NADEALLERGI",
                $"{EscapeDiscordMarkdown(utilityAllergy.Name)} — " +
                $"{utilityAllergy.UtilityUsagePerRound:0.00} utility/runda");

            if (oneVsOneKing is not null)
            {
                AppendAward(
                    sb,
                    "🥊",
                    "EN MOT EN",
                    $"{EscapeDiscordMarkdown(oneVsOneKing.Name)} — " +
                    $"{oneVsOneKing.OneVsOneWinPercentage!.Value:0}% vunna 1v1 " +
                    $"({oneVsOneKing.OneVsOneAttempts} försök)");
            }

            if (duelKing is not null)
            {
                AppendAward(
                    sb,
                    "🎯",
                    "ENTRY-DUELLKUNGEN",
                    $"{EscapeDiscordMarkdown(duelKing.Name)} — " +
                    $"{duelKing.EntrySuccessPercentage:0}% vunna entrydueller");
            }

            if (clutchKing is not null)
            {
                AppendAward(
                    sb,
                    "🧠",
                    "CLUTCHKUNGEN",
                    $"{EscapeDiscordMarkdown(clutchKing.Name)} — " +
                    $"{clutchKing.ClutchWinPercentage!.Value:0}% " +
                    $"({clutchKing.ClutchAttempts} försök)");
            }

            AppendAward(
                sb,
                "💣",
                "SPRÄNGMÄSTAREN",
                $"{EscapeDiscordMarkdown(grenadeMaster.Name)} — " +
                $"{grenadeMaster.UtilityDamagePerRound:0.0} utility damage/runda");

            AppendAward(
                sb,
                "💡",
                "HELLJUSET",
                $"{EscapeDiscordMarkdown(flashMaster.Name)} — " +
                $"{flashMaster.EnemiesFlashedPerRound:0.00} fiender flashade/runda");

            if (backlineOperator is not null)
            {
                AppendAward(
     sb,
     "🐔",
     "HEJARKLACKEN",
     $"{EscapeDiscordMarkdown(backlineOperator.Name)} — " +
     $"{backlineOperator.CowardiceIndex}/100 kycklingindex");
            }
        }
    }


    sb.AppendLine(
        $"*Minst {minimumGroupMatchesForAwards} gruppmatcher av senaste {rankingWindow} för utmärkelser.*");

    if (awardIneligiblePlayers.Count > 0)
    {
        sb.AppendLine();
        sb.AppendLine(
            $"🚫 **Ej med i utmärkelser:** " +
            $"{FormatExcludedPlayers(awardIneligiblePlayers, rankingWindow)} " +
            $"— minst {minimumGroupMatchesForAwards} gruppmatcher krävs.");
    }

    sb.AppendLine();
    sb.AppendLine(
        $"🕐 Uppdaterad <t:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:R>");

    return sb.ToString();
}



static void CalculateCowardiceIndexes(
    IReadOnlyList<PlayerLeaderboardEntry> players)
{
    foreach (var player in players)
    {
        // Fast skala i stället för att jämföra mot gruppens mest
        // aggressiva/passiva spelare. Då blir 100 aldrig bara
        // "mest passiv i just den här gruppen".
        var entryRateAggression =
            NormalizeAbsolute(
                player.EntryRatePercentage,
                passiveValue: 8,
                aggressiveValue: 30);

        var entryAttemptsAggression =
            NormalizeAbsolute(
                player.EntryAttemptsPerMatch,
                passiveValue: 1.5,
                aggressiveValue: 6.0);

        var aggressionScore =
            entryRateAggression * 0.75 +
            entryAttemptsAggression * 0.25;

        var index =
            (int)Math.Round(
                (1 - aggressionScore) * 100,
                MidpointRounding.AwayFromZero);

        player.CowardiceIndex =
            Math.Clamp(index, 5, 95);
    }
}


static double NormalizeAbsolute(
    double value,
    double passiveValue,
    double aggressiveValue)
{
    if (aggressiveValue <= passiveValue)
        return 0.5;

    return Math.Clamp(
        (value - passiveValue) /
        (aggressiveValue - passiveValue),
        0,
        1);
}



static string FormatClutch(
    PlayerLeaderboardEntry player)
{
    if (!player.ClutchWinPercentage.HasValue)
        return "–";

    return $"{player.ClutchWinPercentage.Value:0}%";
}


static string FormatAdvancedCoverage(
    PlayerLeaderboardEntry player)
{
    if (player.AdvancedMatches >= player.Matches)
        return "";

    return $" • ⚠️ {player.AdvancedMatches}/{player.Matches} adv";
}


static string FormatPlayStyle(
    PlayerLeaderboardEntry player)
{
    if (!player.CowardiceIndex.HasValue)
        return "🐔–";

    var index =
        player.CowardiceIndex.Value;

    var emoji =
        index switch
        {
            <= 25 => "🦍",
            <= 45 => "🔥",
            <= 65 => "⚖️",
            <= 80 => "🐢",
            _ => "🐔"
        };

    return $"{emoji}{index}";
}


static string EscapeDiscordMarkdown(string value)
{
    if (string.IsNullOrEmpty(value))
        return value;

    return value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("*", "\\*", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal)
        .Replace("~", "\\~", StringComparison.Ordinal)
        .Replace("`", "\\`", StringComparison.Ordinal)
        .Replace("|", "\\|", StringComparison.Ordinal);
}


// --------------------------------------------------

// KARTSTATISTIK

// --------------------------------------------------



static string BuildMapStatistics(

    IReadOnlyList<MapStatistics> maps,

    int matchesPerPlayer)

{

    var sb =

        new StringBuilder();



    // Säkerställ ordningen även här.

    var orderedMaps =

        maps

            .OrderByDescending(

                x => x.WinRate)

            .ThenByDescending(

                x => x.UniqueMatches)

            .ThenBy(

                x => x.Map)

            .ToList();



    if (orderedMaps.Count == 0)

    {

        sb.AppendLine(

            "Ingen karta har minst 5 unika matcher ännu.");



        sb.AppendLine();



        sb.AppendLine(

            $"🕐 Uppdaterad " +

            $"<t:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:R>");



        return sb.ToString();

    }



    foreach (var map in orderedMaps)

    {

        sb.AppendLine(

            $"### 🗺️ {map.Map}");



        sb.AppendLine(

            $"> 🎮 **{map.UniqueMatches} unika matcher** • " +

            $"👥 {map.PlayerAppearances} spelarresultat");



        sb.AppendLine(

            $"> 🏆 **{map.WinRate:0}% vinst** • " +

            $"⚔️ {map.Kd:0.00} K/D • " +

            $"🔫 {map.Kr:0.00} K/R");



        sb.AppendLine(

            $"> 💥 {map.Adr:0.0} ADR • " +

            $"🎯 {map.HeadshotPercentage:0}% HS • " +

            $"💣 {map.AverageKills:0.0} kills/match");



        sb.AppendLine();

    }



    var homeMap =

        orderedMaps.First();



    var banThis =

        orderedMaps.Last();



    var bloodbath =

        orderedMaps.MaxBy(

            x => x.Adr)!;



    var hsParadise =

        orderedMaps.MaxBy(

            x => x.HeadshotPercentage)!;



    sb.AppendLine(

        "━━━━━━━━━━━━━━━━━━");



    sb.AppendLine(

        "### 🏅 KARTSTATISTIK");



    sb.AppendLine();



    AppendAward(

        sb,

        "🏰",

        "HEMMAPLAN",

        $"{homeMap.Map} — " +

        $"{homeMap.WinRate:0}% vinst");



    AppendAward(

        sb,

        "☠️",

        "BANNLYS SKITEN",

        $"{banThis.Map} — " +

        $"{banThis.WinRate:0}% vinst");



    AppendAward(

        sb,

        "💥",

        "BLODBADET",

        $"{bloodbath.Map} — " +

        $"{bloodbath.Adr:0.0} ADR");



    AppendAward(

        sb,

        "🎯",

        "HS-PARADISET",

        $"{hsParadise.Map} — " +

        $"{hsParadise.HeadshotPercentage:0}% HS");



    sb.AppendLine(

        $"*Kartstatistiken använder gruppmatcher bland upp till " +

        $"{matchesPerPlayer} senaste matcher per spelare.*");



    sb.AppendLine();



    sb.AppendLine(

        "*Endast kartor med minst 5 unika matcher visas.*");



    sb.AppendLine(

        "*Kartorna är sorterade från högst till lägst winrate.*");



    sb.AppendLine();



    sb.AppendLine(

        "*Om flera spelare i gruppen spelar samma match " +

        "räknas den som en unik match, men varje spelares " +

        "prestation räknas i gruppstatistiken.*");



    sb.AppendLine();



    sb.AppendLine(

        $"🕐 Uppdaterad " +

        $"<t:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:R>");



    return sb.ToString();

}





// --------------------------------------------------

// GEMENSAM FORMATERING

// --------------------------------------------------



static void AppendAward(

    StringBuilder sb,

    string emoji,

    string title,

    string value)

{

    sb.AppendLine(

        $"{emoji} **{title}**");



    sb.AppendLine(

        value);



    sb.AppendLine();

}



static string FormatOpponentElo(
    double? averageOpponentElo)
{
    return averageOpponentElo.HasValue
        ? $" • 🆚 ~{averageOpponentElo.Value:0}"
        : "";
}


static string FormatEloDelta(

    int? delta)

{
    if (delta is null)
        return "";

    if (delta > 0)
        return $" • 📈+{delta}/7d";

    if (delta < 0)
        return $" • 📉{delta}/7d";

    return " • ➖0/7d";
}



static string FormatStreak(

    int streak)

{

    if (streak >= 2)

    {

        return

            $" • 🔥 {streak} raka vinster";

    }



    if (streak <= -2)

    {

        return

            $" • 🧊 {Math.Abs(streak)} raka förluster";

    }



    return "";

}



static int ToInt(

    string? value)

{

    return int.TryParse(

        value,

        NumberStyles.Any,

        CultureInfo.InvariantCulture,

        out var result)

            ? result

            : 0;

}



static double ToDouble(

    string? value)

{

    return double.TryParse(

        value,

        NumberStyles.Any,

        CultureInfo.InvariantCulture,

        out var result)

            ? result

            : 0;

}





// --------------------------------------------------

// INTERNA MODELLER

// --------------------------------------------------



internal sealed class FetchedPlayerData

{

    public FaceitPlayer Player { get; init; } = new();



    public FaceitGame Game { get; init; } = new();



    public FaceitStatsResponse FullStats { get; init; } = new();



    public FaceitStatsResponse MonthlyStats { get; init; } = new();



    public int ActivityMatches { get; init; }

}



internal sealed class MonthWindow

{

    public string Key { get; init; } = "";



    public DateTimeOffset FromUtc { get; init; }



    public DateTimeOffset ToUtc { get; init; }



    public DateOnly StartDate { get; init; }



    public DateOnly EndDateExclusive { get; init; }



    public string Label { get; init; } = "";

}



internal sealed class MonthlyPlayerEntry

{

    public string PlayerId { get; init; } = "";



    public string Name { get; init; } = "";



    public int? EloAtMonthEnd { get; init; }



    public int? EloDelta { get; init; }



    public int Matches { get; init; }



    public int Wins { get; init; }



    public int Losses { get; init; }



    public double WinRate { get; init; }



    public double Kd { get; init; }



    public double Adr { get; init; }



    public double AverageMvps { get; init; }



    public int AdvancedMatches { get; set; }



    public double EntryKillsPerMatch { get; set; }



    public double EntrySuccessPercentage { get; set; }

    public int OpponentEloMatches { get; set; }

    public int UnderdogPerformances { get; set; }

    public double UnderdogBonusPoints { get; set; }

    public double Score { get; set; }

}



internal sealed class CalculatedStats

{

    public int Matches { get; init; }



    public int Wins { get; init; }



    public int Losses { get; init; }



    public int TotalKills { get; init; }



    public int TotalMvps { get; init; }



    public double AverageMvps { get; init; }



    public double WinRate { get; init; }



    public double Kd { get; init; }



    public double Kr { get; init; }



    public double AverageKills { get; init; }



    public double Adr { get; init; }



    public double HeadshotPercentage { get; init; }



    public int Streak { get; init; }



    public int TripleKills { get; init; }



    public int QuadroKills { get; init; }



    public int PentaKills { get; init; }

}



internal sealed class PlayerLeaderboardEntry

{

    public string PlayerId { get; init; } = "";



    public string Name { get; init; } = "";



    public int Elo { get; init; }



    public int Level { get; init; }



    public int? EloDelta7Days { get; set; }



    public int Matches { get; init; }



    public int ActivityMatches { get; init; }



    public int Wins { get; init; }



    public int Losses { get; init; }



    public double WinRate { get; init; }



    public double Kd { get; init; }



    public double Kr { get; init; }



    public double AverageKills { get; init; }



    public double Adr { get; init; }



    public double HeadshotPercentage { get; init; }



    public int Streak { get; init; }



    public int TotalKills { get; init; }



    public int TotalMvps { get; init; }



    public double AverageMvps { get; init; }



    public int AdvancedMatches { get; set; }



    public int TotalEntryAttempts { get; set; }



    public double EntryAttemptsPerMatch { get; set; }



    public double EntryKillsPerMatch { get; set; }



    public double EntrySuccessPercentage { get; set; }



    public double EntryRatePercentage { get; set; }



    public int ClutchAttempts { get; set; }



    public double? ClutchWinPercentage { get; set; }



    public double AssistsPerMatch { get; set; }



    public double PistolKillsPerMatch { get; set; }



    public double SniperKillsPerMatch { get; set; }



    public double FirstKillsPerMatch { get; set; }



    public double? AverageOpponentElo { get; set; }



    public int OneVsOneAttempts { get; set; }



    public double? OneVsOneWinPercentage { get; set; }



    public double UtilityUsagePerRound { get; set; }



    public double UtilityDamagePerRound { get; set; }



    public double EnemiesFlashedPerRound { get; set; }



    public double FlashSuccessPercentage { get; set; }



    public int? CowardiceIndex { get; set; }



    public int TripleKills { get; init; }



    public int QuadroKills { get; init; }



    public int PentaKills { get; init; }

}