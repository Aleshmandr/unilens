using Unilens.Features.Navigation;
using Unilens.Symbols;
using Unilens.Tests.Infrastructure;
using Unilens.Workspace;
using static Unilens.Tests.Features.Navigation.NavigationText;

namespace Unilens.Tests.Features.Navigation;

public sealed class CallHierarchyTests(NavigationProjectFixture nav) : IClassFixture<NavigationProjectFixture>
{
    [Fact]
    public async Task BuildsTheIncomingTreeThroughInterfaceDispatchAndMarksUnityMessages()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.Move"), false, 3, 50, Token);

        Assert.Equal(
            [
                "Incoming calls to method void Unit.Move(float distance), depth 3:",
                "- method void BattleLoop.Advance(IMovable)  [via IMovable.Move]",
                "    Assets/Scripts/Battle/BattleLoop.cs:47:21  movable.Move(movable.Speed);",
                "  - method void BattleLoop.RunTurn()",
                "      Assets/Scripts/Battle/BattleLoop.cs:27:17  Advance(unit);",
                "    - method void BattleDebug.OnInspectorGUI()",
                "        Assets/Editor/BattleDebug.cs:13:18  loop.RunTurn();",
                "    - method void BattleLoop.Start()  [Unity message]",
                "        Assets/Scripts/Battle/BattleLoop.cs:18:13  RunTurn();",
                "- method void Unit.Update()  [Unity message]",
                "    Assets/Scripts/Units/Unit.cs:28:13  Move(speed * Time.deltaTime);",
            ],
            Lines(text));
    }

    [Fact]
    public async Task KeepsLocalFunctionsOfTheSameNameApart()
    {
        using FixtureProject fixture = FixtureProject.Create("NavigationProject");
        fixture.WriteText(
            "Assets/Scripts/Battle/Calls.cs",
            """
            namespace Nav.Battle
            {
                public class Calls
                {
                    public void First()
                    {
                        void Step() { Target(); }
                        Step();
                    }

                    public void Second()
                    {
                        void Step() { Target(); }
                        Step();
                    }

                    public void Target() { }
                }
            }
            """);
        ProjectSession session = await fixture.LoadAsync();
        CallHierarchy calls = new(session, new SymbolResolver(session));

        string text = await calls.BuildAsync(await session.GetSynchronizedSolutionAsync(null, Token), SymbolQuery.ByName("Calls.Target"), false, 2, 50, Token);

        Assert.Equal(
            [
                "Incoming calls to method void Calls.Target(), depth 2:",
                "- local function void Step() in Calls.First",
                "    Assets/Scripts/Battle/Calls.cs:7:27  void Step() { Target(); }",
                "  - method void Calls.First()",
                "      Assets/Scripts/Battle/Calls.cs:8:13  Step();",
                "- local function void Step() in Calls.Second",
                "    Assets/Scripts/Battle/Calls.cs:13:27  void Step() { Target(); }",
                "  - method void Calls.Second()",
                "      Assets/Scripts/Battle/Calls.cs:14:13  Step();",
            ],
            Lines(text));
    }

    [Fact]
    public async Task StopsAtTheRequestedDepth()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("IMovable.Move"), false, 1, 50, Token);

        Assert.Equal(
            [
                "Incoming calls to method void IMovable.Move(float distance), depth 1:",
                "- method void BattleLoop.Advance(IMovable)",
                "    Assets/Scripts/Battle/BattleLoop.cs:47:21  movable.Move(movable.Speed);",
            ],
            Lines(text));
    }

    [Fact]
    public async Task KeepsBaseCallsOnlyForTheMemberTheyCall()
    {
        string unitText = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.TakeHit"), false, 1, 50, Token);
        string tankText = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Tank.TakeHit"), false, 1, 50, Token);

        Assert.Equal(
            [
                "Incoming calls to method void Unit.TakeHit(int damage), depth 1:",
                "- method void Tank.TakeHit(int)",
                "    Assets/Scripts/Units/Tank.cs:15:18  base.TakeHit(damage - Armor);",
                "- method void Shell.Launch()",
                "    Assets/Scripts/Units/Tank.cs:38:19  owner.TakeHit(1);",
            ],
            Lines(unitText));

        // HeavyTank's base call reaches Tank.TakeHit; Tank's own base call to Unit.TakeHit does not.
        Assert.Equal(
            [
                "Incoming calls to method void Tank.TakeHit(int damage), depth 1:",
                "- method void HeavyTank.TakeHit(int)",
                "    Assets/Scripts/Units/Tank.cs:23:18  base.TakeHit(damage / 2);",
                "- method void Shell.Launch()  [via Unit.TakeHit]",
                "    Assets/Scripts/Units/Tank.cs:38:19  owner.TakeHit(1);",
            ],
            Lines(tankText));
    }

    [Fact]
    public async Task TreatsTheCopyOfALinkedFileAsTheSameMember()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Linked.Twice"), false, 1, 50, Token);

        Assert.Equal(
            [
                "Incoming calls to method int Linked.Twice(int value), depth 1:",
                "- method void BattleDebug.OnInspectorGUI()",
                "    Assets/Editor/BattleDebug.cs:14:30  Debug.Log(Linked.Twice(loop.Score));",
                "- method void BattleLoop.RunTurn()",
                "    Assets/Scripts/Battle/BattleLoop.cs:34:28  Score = Linked.Twice(Score);",
            ],
            Lines(text));
    }

    [Fact]
    public async Task ListsEventSubscriptionsAndRaisesAsIncomingCalls()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.Damaged"), false, 1, 50, Token);

        string[] lines = Lines(text);
        Assert.Equal("Incoming calls to event Action<int> Unit.Damaged, depth 1:", lines[0]);
        Assert.Contains("    Assets/Scripts/Battle/BattleLoop.cs:26:22  unit.Damaged += OnDamaged;", lines);
        Assert.Contains("    Assets/Scripts/Battle/BattleLoop.cs:41:22  unit.Damaged -= OnDamaged;", lines);
        Assert.Contains("    Assets/Scripts/Units/Unit.cs:21:13  Damaged?.Invoke(damage);", lines);
    }

    [Fact]
    public async Task NotesAUnityMessageWithoutCallers()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.Update"), false, 1, 50, Token);

        Assert.Equal(
            ["Incoming calls to method void Unit.Update(), depth 1:", "No callers in code.", "Note: a Unity message; Unity calls it by name as well."],
            Lines(text));
    }

    [Fact]
    public async Task CutsTheTreeAtTheLimit()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.Move"), false, 3, 2, Token);

        string[] lines = Lines(text);
        Assert.Equal(6, lines.Length);
        Assert.Equal("  - method void BattleLoop.RunTurn()", lines[3]);
        Assert.Equal("… and 3 more; raise limit or lower depth", lines[^1]);
    }

    [Fact]
    public async Task ListsOutgoingCallsWithDispatchNotesAndAssemblies()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("BattleLoop.RunTurn"), true, 2, 50, Token);

        Assert.Equal(
            [
                "Outgoing calls of method void BattleLoop.RunTurn(), depth 2:",
                "- event Action<int> Unit.Damaged  Assets/Scripts/Units/Unit.cs:14:34  (at 26:17)",
                "- method void BattleLoop.OnDamaged(int)  Assets/Scripts/Battle/BattleLoop.cs:50:22  [method group]  (at 26:33)",
                "- method void BattleLoop.Advance(IMovable)  Assets/Scripts/Battle/BattleLoop.cs:45:22  (at 27:17)",
                "  - method void IMovable.Move(float)  Assets/Scripts/Units/IMovable.cs:8:14  [interface]  (at 47:13)",
                "  - property float IMovable.Speed { get; }  Assets/Scripts/Units/IMovable.cs:6:15  [interface]  (at 47:26)",
                "- method void Unit.Fire()  Assets/Scripts/Units/Unit.cs:16:30  [virtual]  (at 28:17)",
                "- method void BattleLoop.Count(out int)  Assets/Scripts/Battle/BattleLoop.cs:55:29  (at 32:13)",
                "- method void BattleLoop.Swap(ref int)  Assets/Scripts/Battle/BattleLoop.cs:60:29  (at 33:13)",
                "- method int Linked.Twice(int)  Assets/Shared/Linked.cs:5:27  (at 34:21)",
                "Also calls assemblies: Nav.Tools (Geometry.Clamp)",
            ],
            Lines(text));
    }

    [Fact]
    public async Task DoesNotMarkABaseCallAsDispatchAndListsConstructors()
    {
        string takeHit = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Tank.TakeHit"), true, 1, 50, Token);
        string fire = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Tank.Fire"), true, 1, 50, Token);

        Assert.Contains("- method void Unit.TakeHit(int)  Assets/Scripts/Units/Unit.cs:18:29  (at 15:13)", Lines(takeHit));
        Assert.Contains("- constructor Shell.Shell(Unit)  Assets/Scripts/Units/Tank.cs:31:16  (at 9:27)", Lines(fire));
    }

    [Fact]
    public async Task FollowsAPartialMethodToItsImplementation()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("Unit.OnMoved"), true, 1, 50, Token);

        Assert.Equal(
            ["Outgoing calls of method void Unit.OnMoved(float distance), depth 1:", "No calls to code of this project.", "Also calls assemblies: UnityEngine (Debug.Log)"],
            Lines(text));
    }

    [Fact]
    public async Task ExplainsThatOnlyCallableSymbolsHaveCalls()
    {
        string text = await nav.Calls.BuildAsync(await nav.SolutionAsync(), SymbolQuery.ByName("BattleLoop.turn"), false, 1, 50, Token);

        Assert.Equal(
            "field int BattleLoop.turn is not called: call_hierarchy works on methods, constructors, properties and events. Use find_references for other symbols.",
            text);
    }
}
