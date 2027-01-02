using Microsoft.FluentUI.AspNetCore.Components;
using Icons = Microsoft.FluentUI.AspNetCore.Components.Icons;

namespace TopFeed.Host.Components.Layout;

/// <summary>A page of the app as the menu shows it and the search finds it.</summary>
/// <param name="Href">Address, relative to the root; "/" for the start page.</param>
/// <param name="Help">What the page is for: the tooltip in the menu.</param>
public sealed record NavPage(string Title, string Href, string Help, Func<Icon> Icon, Func<Icon> ActiveIcon);

public sealed record NavSection(string Title, IReadOnlyList<NavPage> Pages);

/// <summary>The one list of pages, for the menu and the search.</summary>
public static class NavPages
{
    public static IReadOnlyList<NavSection> Sections { get; } =
    [
        new("Overview",
        [
            new("Home", "/", "Overview of devices, open work and the health of all connected systems.", () => new Icons.Regular.Size20.Home(), () => new Icons.Filled.Size20.Home()),
            new("Dashboards", "dashboards", "Charts, numbers and lists about your devices, here or behind a link for a browser or a screen in the office.", () => new Icons.Regular.Size20.Board(), () => new Icons.Filled.Size20.Board()),
            new("New in the inventory", "new", "What came in today, in the last 7 or the last 30 days: assets, DNS names, software and installations.", () => new Icons.Regular.Size20.CalendarAdd(), () => new Icons.Filled.Size20.CalendarAdd()),
        ]),
        new("Inventory",
        [
            new("Devices", "inventory", "All machines the sources report: the TOPdesk assets and the machines not linked to one yet.", () => new Icons.Regular.Size20.LaptopPerson(), () => new Icons.Filled.Size20.LaptopPerson()),
            new("Software catalog", "software", "Software found on the devices: merge spellings, hide products and choose how they are written to TOPdesk.", () => new Icons.Regular.Size20.AppsList(), () => new Icons.Filled.Size20.AppsList()),
            new("Explore", "explore", "Filter, group and count the TOPdesk assets and their software, and export the result.", () => new Icons.Regular.Size20.DataBarHorizontal(), () => new Icons.Filled.Size20.DataBarHorizontal()),
            new("Excel and Power BI", "reporting", "Load the inventory into Excel or Power BI and refresh it there. Read-only.", () => new Icons.Regular.Size20.DocumentTable(), () => new Icons.Filled.Size20.DocumentTable()),
            new("AI assistants", "ai-assistants", "Let assistants such as Claude or GitHub Copilot answer questions with the data of TopFeed (MCP). Read-only, off by default.", () => new Icons.Regular.Size20.Bot(), () => new Icons.Filled.Size20.Bot()),
        ]),
        new("Operations",
        [
            new("Alerts", "alerts", "Problems TopFeed found in the inventory: acknowledge, resolve or mute them.", () => new Icons.Regular.Size20.AlertBadge(), () => new Icons.Filled.Size20.AlertBadge()),
            new("Changes", "changes", "What TopFeed would change in TOPdesk now, what each run wrote, and the approval when writes are paused.", () => new Icons.Regular.Size20.ArrowSwap(), () => new Icons.Filled.Size20.ArrowSwap()),
            new("Sync runs", "runs", "Every scheduled and manual sync: how long it took, what the sources returned and what changed.", () => new Icons.Regular.Size20.ArrowSync(), () => new Icons.Filled.Size20.ArrowSync()),
        ]),
        new("Push agent",
        [
            new("Deployment", "agent", "Install commands and scripts for the push agent on Windows, Linux and macOS.", () => new Icons.Regular.Size20.WindowConsole(), () => new Icons.Filled.Size20.WindowConsole()),
            new("Approvals", "agent-approvals", "Push agents that registered without an enrollment key wait here for approval. Approved agents can be revoked.", () => new Icons.Regular.Size20.ShieldPerson(), () => new Icons.Filled.Size20.ShieldPerson()),
            new("Extensions", "extensions", "Scripts the push agents run on the devices. Their values are stored as custom fields.", () => new Icons.Regular.Size20.PuzzlePiece(), () => new Icons.Filled.Size20.PuzzlePiece()),
        ]),
        new("Settings",
        [
            new("Integrations", "integrations", "The systems TopFeed reads devices from, and the TOPdesk instance it writes to.", () => new Icons.Regular.Size20.PlugConnected(), () => new Icons.Filled.Size20.PlugConnected()),
            new("Integration proxies", "integration-proxies", "Programs in networks TopFeed does not reach, which read integrations there and send the records here. New ones wait for approval.", () => new Icons.Regular.Size20.CloudArrowUp(), () => new Icons.Filled.Size20.CloudArrowUp()),
            new("TOPdesk mapping", "topdesk-mapping", "Which asset templates TopFeed uses, which template a device goes to and which TOPdesk field receives each value.", () => new Icons.Regular.Size20.TableSimple(), () => new Icons.Filled.Size20.TableSimple()),
            new("TOPdesk card", "topdesk-card", "Show live data from TopFeed on the asset itself, inside TOPdesk.", () => new Icons.Regular.Size20.ContactCard(), () => new Icons.Filled.Size20.ContactCard()),
            new("Rules", "rules", "How TopFeed picks the best value for each field, matches records to devices and decides when a device is inactive.", () => new Icons.Regular.Size20.Options(), () => new Icons.Filled.Size20.Options()),
            new("Fields", "fields", "Your own fields, and rules that clean up or split source values before TopFeed merges them.", () => new Icons.Regular.Size20.TextBulletListSquare(), () => new Icons.Filled.Size20.TextBulletListSquare()),
            new("Support links", "support-links", "The button that opens the page of a device at its manufacturer: Lenovo, Dell, HPE, Apple, and addresses of your own.", () => new Icons.Regular.Size20.WindowWrench(), () => new Icons.Filled.Size20.WindowWrench()),
            new("Notifications", "notifications", "Who is told about which alert: by e-mail, as a TOPdesk incident or both.", () => new Icons.Regular.Size20.Mail(), () => new Icons.Filled.Size20.Mail()),
            new("Dry run", "dry-run", "Dry run on or off, and which kinds of changes and which sources stay in dry run.", () => new Icons.Regular.Size20.ShieldCheckmark(), () => new Icons.Filled.Size20.ShieldCheckmark()),
        ]),
        new("System",
        [
            new("Sign-in", "sign-in", "How people sign in: local accounts, Active Directory and Entra ID, and which people and groups may do so with which role.", () => new Icons.Regular.Size20.PersonKey(), () => new Icons.Filled.Size20.PersonKey()),
            new("API keys", "api-keys", "Keys that let push agents register without approval, monitoring tools read detailed health, and Excel, Power BI and AI assistants read data.", () => new Icons.Regular.Size20.Key(), () => new Icons.Filled.Size20.Key()),
            new("Certificates", "certificates", "The HTTPS certificate of this server, the reverse proxy and the certificate authorities TopFeed trusts.", () => new Icons.Regular.Size20.Certificate(), () => new Icons.Filled.Size20.Certificate()),
            new("Network access", "network-access", "Which IP addresses and networks may open which part of TopFeed: the pages, the cards, the dashboards and more.", () => new Icons.Regular.Size20.ShieldGlobe(), () => new Icons.Filled.Size20.ShieldGlobe()),
            new("Syslog", "syslog", "Send the audit log, alerts and errors to a syslog server or SIEM.", () => new Icons.Regular.Size20.DocumentArrowRight(), () => new Icons.Filled.Size20.DocumentArrowRight()),
            new("Audit log", "audit", "Every configuration change and manual decision: who did what and when.", () => new Icons.Regular.Size20.History(), () => new Icons.Filled.Size20.History()),
            new("Reset", "reset", "Start again: clear what TopFeed has collected and keep the settings, or clear everything. Nothing is deleted in TOPdesk.", () => new Icons.Regular.Size20.ArrowReset(), () => new Icons.Filled.Size20.ArrowReset()),
        ]),
        new("Help",
        [
            new("Documentation", "docs", "The documentation of this version of TopFeed, with search. Needs no internet access.", () => new Icons.Regular.Size20.BookOpen(), () => new Icons.Filled.Size20.BookOpen()),
        ]),
    ];

    /// <summary>Pages with every word in their title; if there are none, those whose description has every word.</summary>
    public static IReadOnlyList<NavPage> Search(IReadOnlyList<string> words)
    {
        if (words.Count == 0) return [];
        var pages = Sections.SelectMany(s => s.Pages).ToList();
        bool Has(string text, int from) => words.All(w => w.Length >= from && text.Contains(w, StringComparison.OrdinalIgnoreCase));
        var byTitle = pages.Where(p => Has(p.Title, 2)).OrderByDescending(p => p.Title.StartsWith(words[0], StringComparison.OrdinalIgnoreCase)).ToList();
        return byTitle.Count > 0 ? byTitle : pages.Where(p => Has(p.Help, 4)).ToList();
    }
}
