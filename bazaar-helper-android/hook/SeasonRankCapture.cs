using System.Reflection;
using System.Runtime.CompilerServices;
using BazaarGameShared.TempoNet.Enums;
using BazaarGameShared.TempoNet.Models;
using HarmonyLib;
using Il2CppInterop.Runtime;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.UI.EndOfRun;

namespace BazaarHelper;

internal static class SeasonRankCapture
{
    private static string? pendingRun;
    private static string? stamp;
    private static PlayerRankResponse? refreshedRank;
    private static bool enabled;
    private static bool useLegacyClientCache;
    private static Il2CppSystem.Action<PlayerRankResponse>? listener;

    private static Type? accountSessionType;
    private static Il2CppSystem.Type? accountSessionIl2CppType;
    private static string? refreshedRun;
    private static string? beforeRun;
    private static int? beforeSeasonId;
    private static int? beforeRating;

    internal static void Install(Harmony harmony)
    {
        var type = typeof(EndOfRunRankController);
        var init = AccessTools.Method(type, "Init") ?? throw new MissingMethodException(type.FullName, "Init");

        var legacyRankMember = (MemberInfo?)AccessTools.Property(typeof(ClientCache), "Rank")
            ?? AccessTools.Field(typeof(ClientCache), "Rank");
        if (legacyRankMember != null)
        {
            useLegacyClientCache = true;
            harmony.Patch(init, postfix: new HarmonyMethod(typeof(SeasonRankCapture), nameof(RankReady)));
            enabled = true;
            return;
        }

        // Patch 21.0+ moved rank/season state from ClientCache.Rank into AccountSessionCoordinator,
        // refreshed via GameInstance.FetchPostRunData before EndOfRunRankController.Init runs.
        accountSessionType = AccessTools.TypeByName("TheBazaar.Auth.AccountSessionCoordinator")
            ?? throw new MissingMemberException("TheBazaar.Auth.AccountSessionCoordinator");
        accountSessionIl2CppType = Il2CppType.From(accountSessionType);
        var gameInstanceType = AccessTools.TypeByName("TheBazaar.GameInstance")
            ?? throw new MissingMemberException("TheBazaar.GameInstance");
        var fetchPostRun = AccessTools.Method(gameInstanceType, "FetchPostRunData")
            ?? throw new MissingMethodException(gameInstanceType.FullName, "FetchPostRunData");
        harmony.Patch(
            fetchPostRun,
            prefix: new HarmonyMethod(typeof(SeasonRankCapture), nameof(FetchPostRunPrefix)),
            postfix: new HarmonyMethod(typeof(SeasonRankCapture), nameof(FetchPostRunPostfix)));
        harmony.Patch(init, postfix: new HarmonyMethod(typeof(SeasonRankCapture), nameof(RankReady)));
        useLegacyClientCache = false;
        enabled = true;
    }

    internal static void Reset()
    {
        pendingRun = null;
        stamp = null;
        refreshedRank = null;
        refreshedRun = null;
        beforeRun = null;
        beforeSeasonId = null;
        beforeRating = null;
    }

    internal static void AwaitSettlement(string run)
    {
        if (!enabled || pendingRun == run) return;
        try
        {
            string session = NativeBridge.Session();
            if (session.Length == 0) return;
            if (useLegacyClientCache)
                SubscribeLegacyRank();
            pendingRun = run;
            stamp = session;
            refreshedRank = null;
            refreshedRun = null;
            beforeRun = null;
            beforeSeasonId = null;
            beforeRating = null;
        }
        catch (Exception error) { Recorder.Log.LogWarning("Rank listener unavailable: " + error.GetType().Name); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SubscribeLegacyRank()
    {
        if (listener == null)
            listener = (Action<PlayerRankResponse>)(value => {
                if (pendingRun != null) refreshedRank = value;
            });
        // Account/cache resets can clear listeners. Refresh our registration for each run.
        ClientCache.Rank.Unsubscribe(listener);
        ClientCache.Rank.Subscribe(listener);
    }

    private static void FetchPostRunPrefix()
    {
        string? run = pendingRun;
        if (run == null) return;
        try
        {
            var session = GetAccountSession();
            if (session == null) return;
            beforeRun = run;
            beforeSeasonId = ReadSeasonId(Read(session, "CurrentSeason"));
            beforeRating = Number(Read(session, "RatingRanking"), "Score");
        }
        catch { /* Best-effort pre-settlement snapshot. */ }
    }

    private static void FetchPostRunPostfix(Il2CppSystem.Threading.Tasks.Task? __result)
    {
        string? run = pendingRun;
        if (run == null || __result == null) return;
        try
        {
            var awaiter = __result.GetAwaiter();
            void OnCompleted()
            {
                try
                {
                    awaiter.GetResult();
                    if (pendingRun == run) refreshedRun = run;
                }
                catch { /* Settlement fetch failed; do not mark refreshed. */ }
            }
            if (awaiter.IsCompleted) OnCompleted();
            else awaiter.OnCompleted((Il2CppSystem.Action)(Action)OnCompleted);
        }
        catch { /* Best-effort completion hook. */ }
    }

    private static void RankReady(EndOfRunRankController __instance, EndOfRunScreenController __0,
        Il2CppSystem.Threading.Tasks.Task<bool> __result)
    {
        if (useLegacyClientCache)
        {
            LegacyRankReady(__instance, __0, __result);
            return;
        }
        SdkRankReady(__instance, __result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LegacyRankReady(EndOfRunRankController controller, EndOfRunScreenController screenController,
        Il2CppSystem.Threading.Tasks.Task<bool> initTask)
    {
        string? run = pendingRun;
        string? session = stamp;
        if (run == null || session == null || refreshedRank is not { } value) return;
        try
        {
            // The game takes this copy before refreshing the rank for this settlement.
            var before = screenController.CommonData.CurrentSeasonRank;
            int? ratingBefore = before != null && before.SeasonID == value.SeasonID ? before.Rating : null;
            var awaiter = initTask.GetAwaiter();
            void OnCompleted()
            {
                try
                {
                    if (awaiter.GetResult()) PersistLegacy(controller, run, session, value, ratingBefore);
                }
                catch (Exception error) { Recorder.Log.LogWarning("Rank capture unavailable: " + error.GetType().Name); }
            }
            if (awaiter.IsCompleted) OnCompleted();
            else awaiter.OnCompleted((Il2CppSystem.Action)(Action)OnCompleted);
        }
        catch (Exception error) { Recorder.Log.LogWarning("Rank completion listener unavailable: " + error.GetType().Name); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PersistLegacy(EndOfRunRankController controller, string run, string session,
        PlayerRankResponse value, int? ratingBefore)
    {
        if (pendingRun != run || stamp != session || session != NativeBridge.Session() ||
            value.SeasonID <= 0 || value.Rank != controller.postRunRank ||
            value.Division != controller.postRunRankDivision || value.RankPoints != controller.postRunRankPoints) return;
        var season = ClientCache.CurrentSeason.Value;
        bool sameSeason = ClientCache.CurrentSeason.HasData && season.id == value.SeasonID;
        int position = controller.postRunLeaderboardPosition;
        NativeBridge.SaveRank(run, session, new {
            seasonId = value.SeasonID, rank = value.Rank.ToString(), division = value.Division,
            rankPoints = value.RankPoints, rating = value.Rating, ratingBefore,
            leaderboardPosition = value.Rank == ERank.Legendary && position > 0 ? (int?)position : null,
            seasonName = sameSeason ? season.name : null,
            seasonTitle = sameSeason ? season.title : null,
            seasonStartedAt = sameSeason && season.start.Year > 2000 ? season.start.ToString("O") : null,
            observedAt = DateTimeOffset.UtcNow.ToString("O"),
        });
        Reset();
    }

    private static void SdkRankReady(EndOfRunRankController controller, Il2CppSystem.Threading.Tasks.Task<bool> initTask)
    {
        string? run = pendingRun;
        string? session = stamp;
        if (run == null || session == null || run != refreshedRun) return;
        try
        {
            var awaiter = initTask.GetAwaiter();
            void OnCompleted()
            {
                try
                {
                    if (awaiter.GetResult()) PersistSdk(controller, run, session);
                }
                catch (Exception error) { Recorder.Log.LogWarning("Rank capture unavailable: " + error.GetType().Name); }
            }
            if (awaiter.IsCompleted) OnCompleted();
            else awaiter.OnCompleted((Il2CppSystem.Action)(Action)OnCompleted);
        }
        catch (Exception error) { Recorder.Log.LogWarning("Rank completion listener unavailable: " + error.GetType().Name); }
    }

    private static void PersistSdk(EndOfRunRankController controller, string run, string session)
    {
        if (pendingRun != run || stamp != session || refreshedRun != run || session != NativeBridge.Session()) return;
        var accountSession = GetAccountSession();
        if (accountSession == null) return;
        var standing = Read(accountSession, "RankStanding");
        var rank = Read(standing, "Rank")?.ToString();
        var progress = Read(standing, "Progress");
        var division = Number(progress, "Division") ?? 0;
        var points = Number(progress, "Points") ?? 0;
        var season = Read(accountSession, "CurrentSeason");
        var seasonId = ReadSeasonId(season);
        if (rank is not ("Bronze" or "Silver" or "Gold" or "Diamond" or "Legendary")
            || rank != controller.postRunRank.ToString()
            || division != controller.postRunRankDivision
            || points != controller.postRunRankPoints
            || seasonId is not > 0) return;
        int position = controller.postRunLeaderboardPosition;
        int? rating = Number(Read(accountSession, "RatingRanking"), "Score");
        int? ratingBefore = beforeRun == run && beforeSeasonId == seasonId.Value ? beforeRating : null;
        string? seasonStartedAt = null;
        var startsAtObj = Read(season, "StartsAt");
        if (startsAtObj is Il2CppSystem.DateTimeOffset dto && dto.Year > 2000)
            seasonStartedAt = dto.UtcDateTime.ToString("O");
        else if (startsAtObj is Il2CppSystem.DateTime dt && dt.Year > 2000)
            seasonStartedAt = dt.ToString("O");
        else if (startsAtObj is DateTimeOffset managedDto && managedDto.Year > 2000)
            seasonStartedAt = managedDto.UtcDateTime.ToString("O");
        NativeBridge.SaveRank(run, session, new {
            seasonId = seasonId.Value,
            rank,
            division,
            rankPoints = points,
            rating,
            ratingBefore,
            leaderboardPosition = rank == "Legendary" && position > 0 ? (int?)position : null,
            seasonName = Read(season, "Name") as string,
            seasonTitle = (string?)null,
            seasonStartedAt,
            observedAt = DateTimeOffset.UtcNow.ToString("O"),
        });
        Reset();
    }

    private static object? GetAccountSession()
    {
        if (accountSessionType == null || accountSessionIl2CppType == null) return null;
        var map = Services._serviceMap;
        if (map == null || !map.TryGetValue(accountSessionIl2CppType, out var raw) || raw == null)
            return null;
        if (accountSessionType.IsInstanceOfType(raw)) return raw;
        return Activator.CreateInstance(accountSessionType, raw.Pointer);
    }

    private static int? ReadSeasonId(object? season)
    {
        var id = Read(season, "Id");
        var raw = Read(id, "Value") ?? id;
        return ToInt(raw);
    }

    private static object? Read(object? source, string name)
    {
        if (source == null) return null;
        var type = source.GetType();
        return type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(source)
            ?? type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(source);
    }

    private static int? Number(object? source, string name) => ToInt(Read(source, name));

    private static int? ToInt(object? value) => value switch
    {
        int i => i,
        short s => s,
        ushort u => u,
        byte b => b,
        sbyte sb => sb,
        long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
        _ => null,
    };
}
