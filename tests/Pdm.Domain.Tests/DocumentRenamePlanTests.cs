using Upton.Pdm.SolidWorks;
using Xunit;

namespace Pdm.Domain.Tests;

public sealed class DocumentRenamePlanTests
{
    private static readonly string Model = InProject("夹具.SLDASM");
    private static readonly string NewModel = InProject("左夹具.SLDASM");
    private static readonly string Parent = InProject("总装.SLDASM");
    private static readonly string OtherParent = InProject("另一总装.SLDASM");
    private static readonly string SameName = Path.GetFullPath(Path.Combine("另一项目", "夹具.SLDASM"));
    private static readonly string Drawing = InProject("夹具.SLDDRW");
    private static readonly string NewDrawing = InProject("左夹具.SLDDRW");
    private static readonly string Detail = InProject("装配详图.SLDDRW");
    private static readonly string Part = InProject("定位销.SLDPRT");
    private static readonly string NewPart = InProject("加长定位销.SLDPRT");
    private static string InProject(string file) => Path.GetFullPath(Path.Combine("本项目", file));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TargetCannotAttachToAnExistingBrokenLink(bool onlyOneParent)
    {
        var item = SharedModel();
        if (onlyOneParent) item.CopyParentPath = Parent;
        var saved = References(Parent, OtherParent, Drawing, Detail);
        saved[InProject("未打开的第三装配.SLDASM")] = new() { [NewModel] = NewModel };
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item], saved));
    }

    [Fact]
    public void RenamedComponentCannotCollideWithSuppressedSiblingInAnotherFolder()
    {
        var existing = Path.GetFullPath(Path.Combine("另一个文件夹", Path.GetFileName(NewModel)));
        var saved = References(Parent, OtherParent, Drawing, Detail);
        saved[Parent][existing] = existing;
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([SharedModel()], saved));
    }

    private static DocumentRenameReviewItem SharedModel() => new()
    {
        SourcePath = Model, TargetPath = NewModel, ParentPaths = [Parent, OtherParent],
        DrawingPaths = [Drawing, Detail], RenameDrawingPath = Drawing, RenameDrawingTargetPath = NewDrawing
    };

    // An owner maps its stored CAD paths to the files resolved during the preflight.
    private static Dictionary<string, Dictionary<string, string>> References(params string[] owners) =>
        owners.ToDictionary(owner => owner, _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Model] = Model
        }, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Global_UpdatesAllDirectOwners_ButOnlyRenamesTheChosenDrawing()
    {
        var item = SharedModel();
        item.OtherReferencePaths = [Part];
        var saved = References(Parent, OtherParent, Drawing, Detail, Part);
        var plan = DocumentRenamePlan.Create([item], saved);

        Assert.Empty(plan.Copies);
        Assert.Equal(NewModel, plan.FinalPath(Model));
        Assert.Equal(NewDrawing, plan.FinalPath(Drawing));
        Assert.Equal(Detail, plan.FinalPath(Detail));
        Assert.True(plan.Writes.SetEquals(saved.Keys.Append(Model)));
        Assert.True(plan.Observed.SetEquals(plan.Writes));
        foreach (var owner in saved.Keys)
        {
            Assert.Equal(NewModel, plan.Replacements[owner][Model]);
            plan.VerifyReferences(owner, [Model], [NewModel]);
        }
    }

    [Fact]
    public void Copy_ChangesOnlyChosenParent_AndKeepsOriginalModelAndDrawings()
    {
        var item = SharedModel();
        item.CopyParentPath = OtherParent.ToLowerInvariant();
        item.OtherReferencePaths = [Part];
        var saved = References(Parent, OtherParent, Drawing, Detail, Part);
        var plan = DocumentRenamePlan.Create([item], saved);

        Assert.Empty(plan.Moves);
        Assert.Equal(Model, plan.FinalPath(Model));
        Assert.Equal(NewModel, plan.Copies[Model]);
        Assert.Equal(NewModel, Assert.Single(plan.Targets));
        Assert.Equal(OtherParent, Assert.Single(plan.Writes));
        Assert.Equal(OtherParent, Assert.Single(plan.Replacements).Key);
        Assert.True(plan.Observed.SetEquals(saved.Keys.Append(Model)));
        plan.VerifyReferences(OtherParent, [Model], [NewModel]);
        foreach (var untouched in new[] { Parent, Drawing, Detail, Part })
        {
            plan.VerifyReferences(untouched, [Model], [Model]);
            Assert.Throws<InvalidOperationException>(() => plan.VerifyReferences(untouched, [Model], [NewModel]));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MultipleInstances_ReplaceEverySavedAliasWithoutTouchingSameNameInDifferentDirectory(bool copy)
    {
        var item = SharedModel();
        if (copy) item.CopyParentPath = Parent;
        var saved = References(Parent, OtherParent, Drawing, Detail);
        var alias = Path.GetFullPath(Path.Combine("迁移前", "夹具.SLDASM"));
        saved[Parent][alias] = Model.ToLowerInvariant();
        saved[Parent][SameName] = SameName;
        var plan = DocumentRenamePlan.Create([item], saved);

        Assert.Equal(NewModel, plan.Replacements[Parent][Model]);
        Assert.Equal(NewModel, plan.Replacements[Parent][alias]);
        Assert.DoesNotContain(SameName, plan.Replacements[Parent].Keys);
        string[] before = [Model, Model, alias, SameName];
        plan.VerifyReferences(Parent, before, [SameName, NewModel, NewModel, NewModel]);
        Assert.Throws<InvalidOperationException>(() => plan.VerifyReferences(Parent, before, [SameName, NewModel, NewModel, alias]));
        Assert.Throws<InvalidOperationException>(() => plan.VerifyReferences(Parent, before, [NewModel, NewModel, NewModel, NewModel]));
    }

    [Fact]
    public void CompositeRename_UsesOriginalOwnerPathsAndMergesChangesInEachOwner()
    {
        var item = SharedModel();
        var newParent = InProject("新总装.SLDASM");
        var root = new DocumentRenameReviewItem { SourcePath = Parent, TargetPath = newParent };
        var child = new DocumentRenameReviewItem { SourcePath = Part, TargetPath = NewPart, ParentPaths = [Model, Parent] };
        var saved = References(Parent, OtherParent, Drawing, Detail);
        saved[Parent][Part] = Part;
        saved[Model] = new() { [Part] = Part };
        var plan = DocumentRenamePlan.Create([root, item, child], saved);

        Assert.Equal(newParent, plan.FinalPath(Parent));
        Assert.Equal(NewModel, plan.Replacements[Parent][Model]);
        Assert.Equal(NewPart, plan.Replacements[Parent][Part]);
        Assert.Equal(NewPart, plan.Replacements[Model][Part]);
        plan.VerifyReferences(Parent, [Part, Model], [NewModel, NewPart]);
        plan.VerifyReferences(Model, [Part], [NewPart]);
        plan.VerifyReferences(Drawing, [Model], [NewModel]);
    }

    [Fact]
    public void VerifyReferences_RejectsLostExtraOrRedirectedUntouchedReferences()
    {
        var saved = References(Parent, OtherParent, Drawing, Detail);
        saved[Parent][Part] = Part;
        var plan = DocumentRenamePlan.Create([SharedModel()], saved);
        string[] before = [Model, Part];
        plan.VerifyReferences(Parent, before, [Part.ToLowerInvariant(), NewModel]);
        Assert.Throws<InvalidOperationException>(() => plan.VerifyReferences(Parent, before, [NewModel]));
        Assert.Throws<InvalidOperationException>(() => plan.VerifyReferences(Parent, before, [NewModel, Part, SameName]));
        Assert.Throws<InvalidOperationException>(() => plan.VerifyReferences(Parent, before, [NewModel, NewPart]));
    }

    [Fact]
    public void AdditionalServerOwner_BlocksGlobalButAllowsExplicitCopyToVerifiedParent()
    {
        var item = SharedModel();
        item.ParentPaths = [Parent];
        item.GlobalBlockReason = "另有未取得工作副本的父装配。";
        var saved = References(Parent, Drawing, Detail);
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item], saved));
        item.CopyParentPath = OtherParent;
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item], saved));
        item.CopyParentPath = Parent;
        Assert.Equal(Parent, Assert.Single(DocumentRenamePlan.Create([item], saved).Writes));
        item.CopyBlockReason = "父装配有未保存的修改。";
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item], saved));
    }

    [Fact]
    public void RejectsMissingOrChangedOwnersAndUnrelatedDrawing()
    {
        var item = SharedModel();
        var saved = References(Parent, OtherParent, Drawing);
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item], saved));
        saved[Detail] = new() { [Model] = SameName };
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item], saved));
        saved[Detail][Model] = Model;
        item.DrawingPaths = [Detail];
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item], saved));
    }

    [Fact]
    public void RejectsTargetCollisionsDuplicateSourceAndFileTypeOrDirectoryChange()
    {
        var item = SharedModel();
        var saved = References(Parent, OtherParent, Drawing, Detail);
        foreach (var invalid in new[] { Model.ToLowerInvariant(), Parent, SameName, NewPart, "" })
        {
            item.TargetPath = invalid;
            Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item], saved));
        }
        item.TargetPath = NewModel;
        var other = new DocumentRenameReviewItem { SourcePath = InProject("底座.SLDASM"), TargetPath = NewModel.ToUpperInvariant() };
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item, other], saved));
        other.SourcePath = Model;
        other.TargetPath = InProject("右夹具.SLDASM");
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item, other], saved));
    }

    [Fact]
    public void CopyCannotBeCombinedWithAChildRenameThatWouldChangeTheRetainedOriginal()
    {
        var item = SharedModel();
        item.CopyParentPath = Parent;
        var child = new DocumentRenameReviewItem { SourcePath = Part, TargetPath = NewPart, ParentPaths = [Model] };
        var saved = References(Parent, OtherParent, Drawing, Detail);
        saved[Model] = new() { [Part] = Part };
        Assert.Throws<InvalidOperationException>(() => DocumentRenamePlan.Create([item, child], saved));
    }
}
