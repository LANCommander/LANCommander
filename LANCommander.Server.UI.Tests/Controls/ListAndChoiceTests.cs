using Bunit;
using LANCommander.Server.UI.Controls;
using Microsoft.AspNetCore.Components;

namespace LANCommander.Server.UI.Tests.Controls;

public class ListAndChoiceTests : ControlsTestContext
{
    private static readonly SelectItem<string>[] Directions =
    [
        new("both", "Both ways", Description: "push and pull"),
        new("push", "Push only", Description: "we send"),
        new("pull", "Pull only", Disabled: true),
    ];

    [Fact]
    public void Tag_Muted_IsDrawnMuted()
    {
        var tag = Render<Tag>(p => p.Add(x => x.Muted, true).AddChildContent("Missing"));

        Assert.Contains("lc-tag-muted", tag.Find(".lc-tag").ClassList);
    }

    [Fact]
    public void Tag_Muted_GivesWayToAStatus()
    {
        var tag = Render<Tag>(p => p.Add(x => x.Muted, true).Add(x => x.Danger, true).AddChildContent("Failed"));

        Assert.DoesNotContain("lc-tag-muted", tag.Find(".lc-tag").ClassList);
        Assert.Contains("lc-tag-danger", tag.Find(".lc-tag").ClassList);
    }

    [Fact]
    public void Menu_Tabs_IsHorizontal_AndShowsCounts()
    {
        var menu = Render<Menu>(p => p
            .Add(x => x.Variant, MenuVariant.Tabs)
            .AddChildContent<MenuItem>(item => item.Add(x => x.Href, "/Queue").Add(x => x.Count, 4).AddChildContent("Queue")));

        var nav = menu.Find("nav");

        Assert.Contains("lc-menu-tabs", nav.ClassList);
        Assert.Contains("lc-menu-horizontal", nav.ClassList);
        Assert.Equal("4", menu.Find(".lc-menu-item-count").TextContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MenuItem_Active_OverridesTheAddress(bool active)
    {
        var menu = Render<Menu>(p => p
            .Add(x => x.Variant, MenuVariant.Tabs)
            .AddChildContent<MenuItem>(item => item.Add(x => x.Href, "/elsewhere").Add(x => x.Active, active).AddChildContent("Games")));

        var link = menu.Find("a.lc-menu-item-content");

        Assert.Equal(active, link.ClassList.Contains("lc-menu-item-active"));
        Assert.Equal(active ? "page" : null, link.GetAttribute("aria-current"));
    }

    [Fact]
    public void Typography_MonoAndKicker_AddTheirClasses()
    {
        var text = Render<Typography>(p => p.Add(x => x.Mono, true).Add(x => x.Kicker, true).AddChildContent("Pairing"));

        Assert.Contains("lc-typography-mono", text.Find("span").ClassList);
        Assert.Contains("lc-typography-kicker", text.Find("span").ClassList);
    }

    [Fact]
    public void Steps_Vertical_AddsTheClass()
    {
        var steps = Render<Steps>(p => p.Add(x => x.Vertical, true));

        Assert.Contains("lc-steps-vertical", steps.Find("ol").ClassList);
    }

    [Fact]
    public void Statistic_Tile_AddsTheClass()
    {
        var statistic = Render<Statistic>(p => p.Add(x => x.Title, "Throughput").Add(x => x.Value, "112 MB/s").Add(x => x.Tile, true));

        Assert.Contains("lc-statistic-tile", statistic.Find(".lc-statistic").ClassList);
    }

    [Fact]
    public void Checkbox_Description_ShowsUnderTheLabel()
    {
        var checkbox = Render<Checkbox>(p => p.AddChildContent("Garage").Add(x => x.Description, "Push and pull"));

        Assert.Contains("lc-choice-described", checkbox.Find(".lc-checkbox").ClassList);
        Assert.Equal("Garage", checkbox.Find(".lc-choice-text .lc-checkbox-label").TextContent);
        Assert.Equal("Push and pull", checkbox.Find(".lc-choice-description").TextContent);
    }

    [Fact]
    public void Switch_DescriptionTemplate_ReplacesDescription()
    {
        var control = Render<Switch>(p => p
            .AddChildContent("Send what the games need")
            .Add(x => x.Description, "ignored")
            .Add(x => x.DescriptionTemplate, (RenderFragment)(b => b.AddMarkupContent(0, "<a href=\"#\">8 tools</a>"))));

        Assert.Equal("8 tools", control.Find(".lc-choice-description a").TextContent);
        Assert.DoesNotContain("ignored", control.Markup);
    }

    [Fact]
    public void Switch_WithoutDescription_KeepsThePlainLabel()
    {
        var control = Render<Switch>(p => p.AddChildContent("Enabled"));

        Assert.Empty(control.FindAll(".lc-choice-text"));
        Assert.Equal("Enabled", control.Find(".lc-switch-label").TextContent);
    }

    [Fact]
    public void RadioGroup_MarksTheChosenOption_AndShowsDescriptions()
    {
        var group = Render<RadioGroup<string>>(p => p.Add(x => x.Items, Directions).Add(x => x.Value, "push"));

        var options = group.FindAll("[role=radio]");

        Assert.Equal("false", options[0].GetAttribute("aria-checked"));
        Assert.Equal("true", options[1].GetAttribute("aria-checked"));
        Assert.Equal("we send", options[1].QuerySelector(".lc-radio-description")!.TextContent);
        Assert.NotNull(options[0].QuerySelector(".lc-radio-mark"));
    }

    [Fact]
    public void RadioGroup_Choosing_RaisesValueChanged()
    {
        string? chosen = null;

        var group = Render<RadioGroup<string>>(p => p
            .Add(x => x.Items, Directions)
            .Add(x => x.Value, "both")
            .Add(x => x.ValueChanged, value => chosen = value));

        group.FindAll("[role=radio]")[1].Click();

        Assert.Equal("push", chosen);
    }

    [Fact]
    public void RadioGroup_DisablesTheDisabledItems()
    {
        var group = Render<RadioGroup<string>>(p => p.Add(x => x.Items, Directions));

        Assert.True(group.FindAll("[role=radio]")[2].HasAttribute("disabled"));
    }

    [Fact]
    public void RadioGroup_Cards_DropsTheRadioMark()
    {
        var group = Render<RadioGroup<string>>(p => p.Add(x => x.Items, Directions).Add(x => x.Cards, true));

        Assert.Contains("lc-radio-group-cards", group.Find("[role=radiogroup]").ClassList);
        Assert.Empty(group.FindAll(".lc-radio-mark"));
    }

    [Fact]
    public void DescriptionList_RendersLabelAndValuePairs()
    {
        var list = Render<DescriptionList>(p => p
            .Add(x => x.Divided, true)
            .AddChildContent<DescriptionItem>(item => item.Add(x => x.Label, "Scopes").Add(x => x.Mono, true).AddChildContent("plugin:Sync")));

        Assert.Contains("lc-description-list-divided", list.Find("dl").ClassList);
        Assert.Equal("Scopes", list.Find("dt").TextContent.Trim());
        Assert.Equal("plugin:Sync", list.Find("dd").TextContent);
        Assert.Contains("lc-description-item-mono", list.Find(".lc-description-item").ClassList);
    }

    [Fact]
    public void ItemList_Numbered_IsAnOrderedList_WithNumbers()
    {
        var list = Render<ItemList>(p => p
            .Add(x => x.Numbered, true)
            .AddChildContent<ListItem>(item => item.AddChildContent("Paste the token")));

        Assert.NotNull(list.Find("ol.lc-item-list"));
        Assert.NotNull(list.Find(".lc-list-item-number"));
    }

    [Fact]
    public void ListItem_ShowsIconDescriptionAndExtra()
    {
        var list = Render<ItemList>(p => p.AddChildContent<ListItem>(item => item
            .Add(x => x.Icon, IconType.DownloadSimple)
            .Add(x => x.Description, "244 games need them")
            .Add(x => x.Extra, (RenderFragment)(b => b.AddContent(0, "1.9 GB")))
            .AddChildContent("Basement is short 3 redistributables")));

        Assert.NotNull(list.Find("ul .lc-list-item-icon"));
        Assert.Empty(list.FindAll(".lc-list-item-number"));
        Assert.Equal("244 games need them", list.Find(".lc-list-item-description").TextContent.Trim());
        Assert.Equal("1.9 GB", list.Find(".lc-list-item-extra").TextContent);
    }

    [Fact]
    public void SecretValue_CopiesTheValue()
    {
        var copy = JSInterop.SetupVoid("navigator.clipboard.writeText", "lcp_41dd");
        copy.SetVoidResult();

        var secret = Render<SecretValue>(p => p.Add(x => x.Value, "lcp_41dd").Add(x => x.CopyText, "Copy token"));

        Assert.Equal("lcp_41dd", secret.Find(".lc-secret-value").TextContent);

        secret.Find(".lc-secret-actions button").Click();

        copy.VerifyInvoke("navigator.clipboard.writeText");
        Assert.Contains("Copied", secret.Find(".lc-secret-actions button").TextContent);
    }

    [Fact]
    public void SelectionBar_HidesWithNothingSelected()
    {
        var bar = Render<SelectionBar>(p => p.Add(x => x.Count, 0).Add(x => x.Summary, "nothing"));

        Assert.Empty(bar.FindAll(".lc-selection-bar"));
    }

    [Fact]
    public void SelectionBar_ShowsCountSummaryAndClear()
    {
        var cleared = false;

        var bar = Render<SelectionBar>(p => p
            .Add(x => x.Count, 3)
            .Add(x => x.Summary, "17.7 GB")
            .Add(x => x.Docked, true)
            .Add(x => x.OnClear, () => cleared = true));

        Assert.Equal("3 selected", bar.Find(".lc-selection-bar-count").TextContent);
        Assert.Equal("17.7 GB", bar.Find(".lc-selection-bar-detail").TextContent);
        Assert.Contains("lc-selection-bar-docked", bar.Find(".lc-selection-bar").ClassList);

        bar.Find(".lc-selection-bar-actions button").Click();

        Assert.True(cleared);
    }
}
