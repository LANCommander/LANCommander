namespace LANCommander.Server.UI.Controls;

/// <summary>How a <see cref="Menu"/> is drawn.</summary>
public enum MenuVariant
{
    /// <summary>Compact items, e.g. inside a dropdown.</summary>
    Default,

    /// <summary>The application's main navigation: 36px items with icons and a selection rail.</summary>
    Sidebar,

    /// <summary>The sections of an edit page: 32px text items under optional <see cref="MenuGroup"/> kickers.</summary>
    Section,

    /// <summary>
    /// A page's tabs, each a link to its own route: items side by side over a hairline, the open one
    /// underlined in the accent. An item's <see cref="MenuItem.Count"/> is a pill beside its label.
    /// Always horizontal.
    /// </summary>
    Tabs,
}
