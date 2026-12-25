using System.Reflection;
using CsCheck;
using Multiplayer.Client;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace GameTests;

[NonParallelizable] // The role list is shared by every dialog
public class RitualProperties
{
    // Syncing patches the methods below, and both ritual types share their compiled code.
    [OneTimeSetUp]
    public void SetUp() => Assert.That(PatchesMatchTheGame.SyncFailures.Value, Is.Empty);

    // 7e239ad, lost again in the 1.5 update: assigning a role read a list that only the player looking at the dialog had.
    [Test]
    public void ARitualRoleGoesToTheSameColonistForEveryPlayer() =>
        SameForEveryPlayer<PawnRitualRoleSelectionWidget, RitualRole>(HeadlessGame.Blank<RitualRoleColonist>);

    [Test]
    public void APsychicRitualRoleGoesToTheSameColonistForEveryPlayer() =>
        SameForEveryPlayer<PawnPsychicRitualRoleSelectionWidget, PsychicRitualRoleDef>(HeadlessGame.Blank<PsychicRitualRoleDef>);

    // Another mod's ritual shares the compiled code too, but nothing registers it here.
    [Test]
    public void AModdedRitualStillAssignsItsOwnRoles() =>
        SameForEveryPlayer<ModdedWidget, ModdedRole>(() => new ModdedRole());

    private static void SameForEveryPlayer<TWidget, TRole>(Func<TRole> newRole)
        where TWidget : PawnRoleSelectionWidgetBase<TRole>
        where TRole : class, ILordJobRole
    {
        var groupSizes = Gen.Int[1, 3].Array[0, 4];
        Gen.Select(groupSizes, groupSizes).Sample((ritual, otherRitual) =>
        {
            using var game = new HeadlessGame();
            var roles = Groups(ritual, newRole);
            var pawn = HeadlessGame.Blank<Pawn>();

            // One player has this dialog open. The other last looked at another ritual, or at none.
            var looking = Assign(roles, drawnLast: roles);
            var notLooking = Assign(roles, drawnLast: Groups(otherRitual, newRole));

            Assert.That(notLooking, Is.EqualTo(looking));
            Assert.That(looking, Is.EqualTo(roles.Take(1).Select(g => g.First())), "the first role takes the colonist");

            List<object> Assign(List<IGrouping<string, TRole>> ofRitual, List<IGrouping<string, TRole>> drawnLast)
            {
                var shared = PawnRoleSelectionWidgetBase<TRole>.rolesGroupedTmp;
                shared.Clear();
                shared.AddRange(drawnLast);

                var assignments = DispatchProxy.Create<ILordJobAssignmentsManager<TRole>, Assignments>();
                var recorded = (Assignments)(object)assignments;
                recorded.RoleGroups = ofRitual;
                var widget = HeadlessGame.Blank<TWidget>();
                widget.assignments = assignments;

                SyncDictDlc.WithRoleGroups<TWidget, TRole>(widget).TryAssignAnyRole(pawn);
                return recorded.Assigned;
            }
        }, iter: 200, threads: 1);
    }

    private static List<IGrouping<string, TRole>> Groups<TRole>(int[] sizes, Func<TRole> newRole) =>
        sizes.SelectMany((size, i) => Enumerable.Range(0, size).Select(_ => (Key: $"group{i}", Role: newRole())))
            .GroupBy(r => r.Key, r => r.Role).ToList();

    public class ModdedRole : ILordJobRole
    {
        public int MaxCount => 1;
        public int MinCount => 0;
        public TaggedString Label => "role";
        public TaggedString LabelCap => "Role";
        public TaggedString CategoryLabel => "role";
        public TaggedString CategoryLabelCap => "Role";
    }

    public class ModdedWidget() : PawnRoleSelectionWidgetBase<ModdedRole>(null, null);

    /// Accepts everyone for every role and remembers who asked.
    public class Assignments : DispatchProxy
    {
        public object RoleGroups = null!;
        public readonly List<object> Assigned = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "RoleGroups":
                    return RoleGroups;
                case "AssignedPawns":
                    return Array.Empty<Pawn>();
                case "TryAssign":
                    Assigned.Add(args![1]!);
                    args[2] = Activator.CreateInstance(method.GetParameters()[2].ParameterType.GetElementType()!); // Why not: no reason
                    return true;
                default:
                    return method.ReturnType is { IsValueType: true } type && type != typeof(void) ? Activator.CreateInstance(type) : null;
            }
        }
    }
}
