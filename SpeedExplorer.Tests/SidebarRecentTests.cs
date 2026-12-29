using System.Drawing;
using System.Windows.Forms;

namespace SpeedExplorer.Tests;

public sealed class SidebarRecentTests
{
    private static TreeNode Node(string tag) => new TreeNode(tag) { Tag = tag };
    private static TreeNode Separator(string block) => new TreeNode("") { Tag = $"SEPARATOR:{block}" };
    private static List<TreeNode> Recent(string[] tags) => tags.Select(t => Node(t)).ToList();
    private static string[] Tags(TreeView tree) => tree.Nodes.Cast<TreeNode>().Select(n => (string)n.Tag!).ToArray();

    [Fact]
    public void ReplaceRecentBlock_LastBlock_ReplacesWithoutDuplicating()
    {
        var tree = new TreeView();
        tree.Nodes.Add(Node("ThisPC"));
        tree.Nodes.Add(Separator("recent"));
        tree.Nodes.Add(Node("old1"));
        tree.Nodes.Add(Node("old2"));

        MainForm.SidebarController.ReplaceRecentBlock(tree.Nodes, Recent(["new1", "new2"]), tree.Nodes.Count, _ => { }, Color.Black);

        Assert.Equal(new[] { "ThisPC", "SEPARATOR:recent", "new1", "new2" }, Tags(tree));
    }

    [Fact]
    public void ReplaceRecentBlock_MiddleBlock_PreservesFollowingBlocks()
    {
        var tree = new TreeView();
        tree.Nodes.Add(Node("ThisPC"));
        tree.Nodes.Add(Separator("recent"));
        tree.Nodes.Add(Node("old1"));
        tree.Nodes.Add(Separator("pinned"));
        tree.Nodes.Add(Node("pinned1"));

        MainForm.SidebarController.ReplaceRecentBlock(tree.Nodes, Recent(["new1"]), tree.Nodes.Count, _ => { }, Color.Black);

        Assert.Equal(new[] { "ThisPC", "SEPARATOR:recent", "new1", "SEPARATOR:pinned", "pinned1" }, Tags(tree));
    }

    [Fact]
    public void ReplaceRecentBlock_EmptyNewNodes_RemovesSeparatorAndOldNodes()
    {
        var tree = new TreeView();
        tree.Nodes.Add(Node("ThisPC"));
        tree.Nodes.Add(Separator("recent"));
        tree.Nodes.Add(Node("old1"));
        tree.Nodes.Add(Separator("pinned"));
        tree.Nodes.Add(Node("pinned1"));

        MainForm.SidebarController.ReplaceRecentBlock(tree.Nodes, new List<TreeNode>(), tree.Nodes.Count, _ => { }, Color.Black);

        Assert.Equal(new[] { "ThisPC", "SEPARATOR:pinned", "pinned1" }, Tags(tree));
    }

    [Fact]
    public void ReplaceRecentBlock_NoExistingBlock_InsertsAtGivenPosition()
    {
        var tree = new TreeView();
        tree.Nodes.Add(Node("ThisPC"));
        tree.Nodes.Add(Separator("pinned"));
        tree.Nodes.Add(Node("pinned1"));

        MainForm.SidebarController.ReplaceRecentBlock(tree.Nodes, Recent(["new1"]), 1, _ => { }, Color.Black);

        Assert.Equal(new[] { "ThisPC", "SEPARATOR:recent", "new1", "SEPARATOR:pinned", "pinned1" }, Tags(tree));
    }

    [Fact]
    public void ReplaceRecentBlock_NoExistingBlock_EmptyNewNodes_IsNoOp()
    {
        var tree = new TreeView();
        tree.Nodes.Add(Node("ThisPC"));

        MainForm.SidebarController.ReplaceRecentBlock(tree.Nodes, new List<TreeNode>(), tree.Nodes.Count, _ => { }, Color.Black);

        Assert.Equal(new[] { "ThisPC" }, Tags(tree));
    }
}
