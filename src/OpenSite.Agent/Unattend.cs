using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OpenSite.Agent;

/// <summary>Answers for Windows Setup. The password in here is random and is replaced as soon as Windows runs.</summary>
static partial class Unattend
{
    [GeneratedRegex(@"^\s*Default system UI language\s*:\s*([A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*)\s*$")] private static partial Regex UiLanguage();
    /// <summary>The language in a line of "dism /Get-Intl", or null.</summary>
    public static string? LanguageIn(string line) => UiLanguage().Match(line) is { Success: true } m ? m.Groups[1].Value : null;

    public sealed record Answers(string ComputerName, string Password, string? ProductKey, string? Owner, string? Organization, string? TimeZone, string? Language, string? Keyboard, string Architecture, string? ImageLanguage = null);

    public static byte[] Build(Answers a)
    {
        XNamespace u = "urn:schemas-microsoft-com:unattend", wcm = "http://schemas.microsoft.com/WMIConfig/2002/State";
        XElement? Text(string name, string? value) => string.IsNullOrWhiteSpace(value) ? null : new(u + name, value);
        XElement Component(string name, params object?[] content) => new(u + "component", new XAttribute("name", name), new XAttribute("processorArchitecture", a.Architecture.Equals("arm64", StringComparison.OrdinalIgnoreCase) ? "arm64" : "amd64"),
            new XAttribute("publicKeyToken", "31bf3856ad364e35"), new XAttribute("language", "neutral"), new XAttribute("versionScope", "nonSxS"), content);
        XElement Password(string name) => new(u + name, new XElement(u + "Value", Convert.ToBase64String(Encoding.Unicode.GetBytes(a.Password + name))), new XElement(u + "PlainText", "false"));
        // Windows stops and asks for everything that is missing here
        string shown = a.ImageLanguage is { Length: > 0 } i ? i : "en-US", region = a.Language is { Length: > 0 } l ? l : shown, keyboard = a.Keyboard is { Length: > 0 } k ? k : region;
        var document = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement(u + "unattend", new XAttribute(XNamespace.Xmlns + "wcm", wcm),
            new XElement(u + "settings", new XAttribute("pass", "specialize"),
                Component("Microsoft-Windows-Shell-Setup", new XElement(u + "ComputerName", a.ComputerName), Text("ProductKey", a.ProductKey), Text("RegisteredOrganization", a.Organization), Text("RegisteredOwner", a.Owner), Text("TimeZone", a.TimeZone)),
                Component("Microsoft-Windows-Deployment", new XElement(u + "RunSynchronous", new XElement(u + "RunSynchronousCommand", new XAttribute(wcm + "action", "add"),
                    new XElement(u + "Order", 1), new XElement(u + "Description", "OpenSite agent"), new XElement(u + "Path", @"cmd.exe /d /c """"%SystemDrive%\Program Files\OpenSite Agent\opensite-agent.exe"" osd-register"""))))),
            new XElement(u + "settings", new XAttribute("pass", "oobeSystem"),
                Component("Microsoft-Windows-International-Core", Text("InputLocale", keyboard), Text("SystemLocale", region), Text("UILanguage", a.ImageLanguage), Text("UserLocale", region)),
                Component("Microsoft-Windows-Shell-Setup",
                    new XElement(u + "OOBE", new XElement(u + "HideEULAPage", "true"), new XElement(u + "HideLocalAccountScreen", "true"), new XElement(u + "HideOnlineAccountScreens", "true"), new XElement(u + "HideWirelessSetupInOOBE", "true"), new XElement(u + "ProtectYourPC", "3")),
                    new XElement(u + "UserAccounts", Password("AdministratorPassword")))))); // the agent ends what Windows still wants to ask, see FirstRun
        using var m = new MemoryStream();
        document.Save(m);
        return m.ToArray();
    }

    /// <summary>What Windows accepts as a computer name: up to 15 letters, digits and hyphens, not only digits.</summary>
    public static string Name(string wanted)
    {
        var n = new string(wanted.ToUpperInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(15).ToArray()).Trim('-');
        return n.Length == 0 ? "PC" : n.All(char.IsAsciiDigit) ? Name("PC-" + n) : n;
    }
}
