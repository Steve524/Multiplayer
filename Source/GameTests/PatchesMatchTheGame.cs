using System.Reflection;
using HarmonyLib;
using Multiplayer.Client;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace GameTests;

/// <summary>
/// The mod names thousands of game members in attributes and strings the compiler can't check. A game update that
/// renames one leaves a feature unsynced, which shows up as a desync. The names are finite, so this tries them all.
/// </summary>
[NonParallelizable]
public class PatchesMatchTheGame
{
    // Patches stay applied, as in the game. Undoing each one would triple the time.
    private static readonly Harmony Harmony = new("mp.tests");

    private static readonly (string Reason, Type Error) LaxCalls =
        ("leaves a callvirt to a static method, which only the game's own runtime accepts", typeof(MissingMethodException));

    // These can't be judged without the game. Its log must stay free of "FAIL:" for them.
    private static readonly Dictionary<string, (string Reason, Type Error)> NeedsTheGame = new()
    {
        ["AsyncTime.ReceiveLetterPause"] = LaxCalls,
        ["Patches.AnyPawnBlockingMapRemovalPatch"] = LaxCalls,
        ["Patches.IsValidColonyPawnPatch"] = LaxCalls,
        ["Patches.PawnIsColonistPatch"] = LaxCalls,
        ["Patches.ValidatePawnPatch"] = LaxCalls,
        ["SyncMethods+ITab_ContentsBooks_DoRow_Patch"] = LaxCalls,
        ["Patches.DraftedMove_GotoFeedbackPatch"] = LaxCalls,
        ["Util.HugsLib_OverrideConfigsPatch"] = ("reads the game's config folder", typeof(ArgumentNullException))
    };

    private static string ShortName(Type type) => type.FullName!.Replace("Multiplayer.Client.", "");

    private static IEnumerable<TestCaseData> PatchClasses() =>
        typeof(MP).Assembly.GetTypes()
            .Where(t => HarmonyMethodExtensions.GetFromType(t) is { Count: > 0 })
            .Select(t => new TestCaseData(t.FullName).SetArgDisplayNames(ShortName(t)));

    [TestCaseSource(nameof(PatchClasses))]
    public void PatchClassAppliesToTheInstalledGame(string typeName)
    {
        var type = typeof(MP).Assembly.GetType(typeName)!;
        try
        {
            Harmony.CreateClassProcessor(type).Patch();
        }
        catch (Exception e) when (NeedsTheGame.TryGetValue(ShortName(type), out var expected) && e.GetBaseException().GetType() == expected.Error)
        {
            Assert.Ignore(expected.Reason);
        }
    }

    [Test]
    public void EverySyncedMemberExistsInTheInstalledGame()
    {
        Assert.That(SyncFailures.Value, Is.Empty);
        Assert.That(Sync.handlers, Has.Count.GreaterThan(500));
    }

    /// Registers everything the mod syncs, once per run, as it does at startup. Holds what went wrong.
    internal static readonly Lazy<List<Exception>> SyncFailures = new(() =>
    {
        Prefs.data ??= new PrefsData();
        MpReflection.allAssembliesHook = () => [typeof(Game).Assembly, typeof(MP).Assembly];
        TypeCache.CacheTypeHierarchy();
        TypeCache.CacheTypeByName();
        RwSerialization.Init();
        SyncDict.Init();

        // The groups SyncGame.Init runs, which logs failures instead of throwing.
        var failures = new List<Exception>();
        foreach (var init in new[] { SyncMethods.Init, SyncFields.Init, SyncDelegates.Init, SyncActions.Init, () => Sync.RegisterAllAttributes(typeof(MP).Assembly) })
        {
            try { init(); }
            catch (Exception e) { failures.Add(e); }
        }
        return failures;
    });
}
