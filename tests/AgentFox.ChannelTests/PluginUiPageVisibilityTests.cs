using AgentFox.Plugins.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace AgentFox.ChannelTests;

/// <summary>
/// A plugin page may hide itself from the navigation per request (<see cref="PluginUiPage.IsVisible"/>): the premium
/// Protection page is listed only for an account with the protection features on. A page without a check is always
/// listed, and a check that fails hides the page rather than failing the whole navigation list.
/// </summary>
[TestClass]
public class PluginUiPageVisibilityTests
{
    private static readonly IServiceProvider Services = new ServiceCollection().BuildServiceProvider();

    private static PluginUiPage Page(Func<IServiceProvider, bool>? visible) => new()
    {
        Slug = "example", Title = "Example", Assets = new NullFileProvider(), IsVisible = visible
    };

    [TestMethod]
    public void APageWithoutACheck_IsListed() => Assert.IsTrue(Page(null).IsListed(Services));

    [TestMethod]
    public void APageIsListedOnlyWhileItsCheckSaysSo()
    {
        var on = false;
        var page = Page(_ => on);
        Assert.IsFalse(page.IsListed(Services));
        on = true;
        Assert.IsTrue(page.IsListed(Services), "asked again on every request, so a runtime switch needs no restart");
    }

    [TestMethod]
    public void ACheckThatThrows_HidesThePage() =>
        Assert.IsFalse(Page(_ => throw new InvalidOperationException("boom")).IsListed(Services));
}
