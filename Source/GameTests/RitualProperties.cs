using System.Reflection;
using CsCheck;
using Multiplayer.Client;
using RimWorld;

namespace GameTests;

[NonParallelizable] // The role list is shared by every dialog
public class RitualProperties
{
    // 7e239ad, lost again in the 1.5 update: assigning a role read a list that only the player looking at the dialog had.
    [Test]
    public void ARoleCommandSeesItsOwnRitualsRolesWhateverThisPlayerDrewLast()
    {
        var groups = Gen.Int[1, 3].Array[0, 4];
        Gen.Select(groups, groups).Sample((ritual, drawnLast) =>
        {
            var expected = Groups("ritual", ritual);
            var shared = PawnRoleSelectionWidgetBase<RitualRole>.rolesGroupedTmp;
            shared.Clear();
            shared.AddRange(Groups("other", drawnLast));

            var assignments = DispatchProxy.Create<ILordJobAssignmentsManager<RitualRole>, Assignments>();
            ((Assignments)(object)assignments).Groups = expected;
            var widget = HeadlessGame.Blank<PawnRitualRoleSelectionWidget>();
            widget.assignments = assignments;

            Assert.That(SyncDictDlc.WithRoleGroups<PawnRitualRoleSelectionWidget, RitualRole>(widget), Is.SameAs(widget));
            Assert.That(shared.Select(g => g.Key), Is.EqualTo(expected.Select(g => g.Key)));
            Assert.That(shared.SelectMany(g => g), Is.EqualTo(expected.SelectMany(g => g)));
        }, iter: 300, threads: 1);
    }

    private static List<IGrouping<string, RitualRole>> Groups(string name, int[] sizes) =>
        sizes.SelectMany((size, i) => Enumerable.Range(0, size).Select(_ => (Key: $"{name}{i}", Role: (RitualRole)HeadlessGame.Blank<RitualRoleColonist>())))
            .GroupBy(r => r.Key, r => r.Role).ToList();

    public class Assignments : DispatchProxy
    {
        public List<IGrouping<string, RitualRole>> Groups = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == "RoleGroups" ? Groups : throw new NotSupportedException(method.Name);
    }
}
