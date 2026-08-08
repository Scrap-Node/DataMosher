namespace DataMosher.Core.Tests;

public class MoshScriptTests
{
    [Fact]
    public void Apply_Adds_To_The_Effective_Plan()
    {
        var script = new MoshScript();
        script.Apply(new DeleteFrame(5));

        Assert.True(script.EffectivePlan().TryGetValue(5, out var op));
        Assert.Equal(new DeleteFrame(5), op);
    }

    [Fact]
    public void DuplicateFrame_With_Times_Below_Two_Is_Rejected()
    {
        var script = new MoshScript();
        Assert.Throws<ArgumentOutOfRangeException>(() => script.Apply(new DuplicateFrame(3, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => script.Apply(new DuplicateFrame(3, 0)));
    }

    [Fact]
    public void Later_Operation_On_The_Same_Frame_Wins_In_The_Effective_Plan()
    {
        var script = new MoshScript();
        script.Apply(new DeleteFrame(5));
        script.Apply(new DuplicateFrame(5, 3)); // change d'avis : dupliquer plutôt que supprimer

        var plan = script.EffectivePlan();
        Assert.Equal(new DuplicateFrame(5, 3), plan[5]);
    }

    [Fact]
    public void ClearFrame_Removes_The_Frame_From_The_Effective_Plan()
    {
        // Reproduit un "clic bascule" : supprimer, puis re-cliquer la même
        // frame pour revenir à son état d'origine.
        var script = new MoshScript();
        script.Apply(new DeleteFrame(5));
        script.Apply(new ClearFrame(5));

        Assert.False(script.EffectivePlan().ContainsKey(5));
    }

    [Fact]
    public void Undo_Reverts_The_Last_Operation_Regardless_Of_Which_Frame_It_Touched()
    {
        var script = new MoshScript();
        script.Apply(new DeleteFrame(1));
        script.Apply(new DuplicateFrame(9, 4));

        script.Undo();

        var plan = script.EffectivePlan();
        Assert.True(plan.ContainsKey(1));
        Assert.False(plan.ContainsKey(9));
    }

    [Fact]
    public void Redo_Reapplies_What_Undo_Reverted()
    {
        var script = new MoshScript();
        script.Apply(new DeleteFrame(1));
        script.Undo();
        script.Redo();

        Assert.True(script.EffectivePlan().ContainsKey(1));
        Assert.False(script.CanRedo);
    }

    [Fact]
    public void Applying_After_An_Undo_Clears_The_Redo_Stack()
    {
        var script = new MoshScript();
        script.Apply(new DeleteFrame(1));
        script.Undo();
        script.Apply(new DeleteFrame(2)); // nouvelle branche : "refaire" la suppression de 1 n'a plus de sens

        Assert.False(script.CanRedo);
    }

    [Fact]
    public void Undo_And_Redo_On_An_Empty_Script_Are_No_Ops()
    {
        var script = new MoshScript();
        script.Undo();
        script.Redo();

        Assert.False(script.CanUndo);
        Assert.False(script.CanRedo);
        Assert.Empty(script.Applied);
    }

    [Fact]
    public void ResetAll_Clears_Everything()
    {
        var script = new MoshScript();
        script.Apply(new DeleteFrame(1));
        script.Apply(new DuplicateFrame(2, 5));
        script.Undo();

        script.ResetAll();

        Assert.Empty(script.Applied);
        Assert.False(script.CanUndo);
        Assert.False(script.CanRedo);
        Assert.Empty(script.EffectivePlan());
    }
}
