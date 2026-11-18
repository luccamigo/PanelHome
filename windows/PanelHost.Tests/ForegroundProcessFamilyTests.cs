using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PanelHost.Services;

namespace PanelHost.Tests;

[TestClass]
public sealed class ForegroundProcessFamilyTests
{

    [TestMethod]
    public void Family_is_bounded_same_image_and_excludes_unrelated_or_reused_parent()
    {
        var nodes = new[] { new ForegroundProcessNode(1, 99, "browser.exe"), new(2, 1, "BROWSER.exe"),
            new(3, 2, "browser.exe"), new(4, 3, "browser.exe"), new(5, 4, "browser.exe"), new(6, 5, "browser.exe"),
            new(7, 1, "other.exe"), new(8, 99, "browser.exe"), new(9, 1, "browser.exe") };
        var family = ForegroundProcessFamily.Select(1, nodes, id => id == 9 ? 0 : id);
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4, 5 }, family.Keys.ToArray());
    }

    [TestMethod]
    public void Foreground_child_can_use_gpu_sibling_but_not_another_browser_root()
    {
        var nodes = new[] { new ForegroundProcessNode(1, 99, "app.exe"), new(2, 1, "app.exe"),
            new(3, 1, "app.exe"), new(4, 99, "app.exe") };
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3 }, ForegroundProcessFamily.Select(2, nodes, id => id).Keys.ToArray());
    }

    [TestMethod]
    public void Cycles_and_missing_identity_fail_closed()
    {
        var nodes = new[] { new ForegroundProcessNode(1, 2, "app"), new(2, 1, "app") };
        Assert.IsTrue(ForegroundProcessFamily.Select(1, nodes, _ => 1).Count <= 2);
        Assert.AreEqual(0, ForegroundProcessFamily.Select(1, nodes, _ => null).Count);
    }

    [TestMethod]
    public void Member_limit_and_inaccessible_children_bound_collection()
    {
        var nodes = new[] { new ForegroundProcessNode(1, 0, "app") }
            .Concat(Enumerable.Range(2, 1000).Select(id => new ForegroundProcessNode(id, 1, "app")));
        var family = ForegroundProcessFamily.Select(1, nodes, id => id == 2 ? null : id);
        Assert.AreEqual(256, family.Count);
        Assert.IsFalse(family.ContainsKey(2));
    }

}
