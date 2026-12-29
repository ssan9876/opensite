namespace OpenSite.Server;

public sealed record PermissionInfo(string Id, string Area, string Description);

public static class Permissions
{
    public const string All = "*";
    public const string SiteRead = "site.read", SiteManage = "site.manage";
    public const string SecurityRead = "security.read", SecurityManage = "security.manage";
    public const string MonitoringRead = "monitoring.read", AuditRead = "audit.read";
    public const string DeviceRead = "device.read", DeviceManage = "device.manage", DeviceKeys = "device.keys";
    public const string AppRead = "app.read", AppManage = "app.manage", AppDeploy = "app.deploy", ContentManage = "content.manage";
    public const string UpdateRead = "update.read", UpdateManage = "update.manage";
    public const string OsdRead = "osd.read", OsdManage = "osd.manage", OsdDeploy = "osd.deploy";

    public static readonly PermissionInfo[] Catalog =
    [
        new(SiteRead, "Site", "View site settings and servers"),
        new(SiteManage, "Site", "Change site settings, servers and roles"),
        new(SecurityRead, "Security", "View administrative users and roles"),
        new(SecurityManage, "Security", "Manage administrative users and roles"),
        new(MonitoringRead, "Monitoring", "View status messages and deployments"),
        new(AuditRead, "Monitoring", "View the audit log"),
        new(DeviceRead, "Assets", "View devices, collections and inventory"),
        new(DeviceManage, "Assets", "Manage devices and collections"),
        new(DeviceKeys, "Assets", "See BitLocker recovery passwords"),
        new("app.read", "Software", "View applications and packages"),
        new("app.manage", "Software", "Create and change applications and packages"),
        new("app.deploy", "Software", "Deploy applications and packages"),
        new(UpdateRead, "Software", "View Windows updates and update rings"),
        new(UpdateManage, "Software", "Approve Windows updates and change update rings"),
        new("osd.read", "Operating systems", "View images, drivers and task sequences"),
        new("osd.manage", "Operating systems", "Create and change images, drivers and task sequences"),
        new("osd.deploy", "Operating systems", "Deploy operating systems (can erase disks)"),
        new("content.manage", "Content", "Distribute content and manage distribution points"),
    ];

    static readonly string[] Reads = Catalog.Select(p => p.Id).Where(p => p.EndsWith(".read")).ToArray();

    public static readonly (string Name, string Description, string[] Permissions)[] BuiltInRoles =
    [
        ("Full Administrator", "All permissions, including security.", [All]),
        ("Infrastructure Administrator", "Manages the site, servers and distribution points.", [SiteRead, SiteManage, "content.manage", MonitoringRead, "device.read"]),
        ("Asset Manager", "Manages devices, collections and agent installation.", [DeviceRead, DeviceManage, MonitoringRead, SiteRead]),
        ("Application Administrator", "Creates and deploys applications.", ["app.read", "app.manage", "app.deploy", "content.manage", "device.read", MonitoringRead, SiteRead]),
        ("Software Update Manager", "Approves Windows updates and manages update rings.", [UpdateRead, UpdateManage, DeviceRead, MonitoringRead, SiteRead]),
        ("Operating System Deployment Manager", "Manages and deploys images and task sequences.", ["osd.read", "osd.manage", "osd.deploy", "app.read", "content.manage", "device.read", MonitoringRead, SiteRead]),
        ("Security Administrator", "Manages administrative users and roles.", [SecurityRead, SecurityManage, AuditRead, SiteRead]),
        ("Read-only Analyst", "Views everything, changes nothing.", Reads),
    ];

    public static bool Has(IReadOnlyCollection<string> held, string needed) => held.Contains(All) || held.Contains(needed);

    /// <summary>Nobody may grant, or take over an account with, more access than they hold themselves.</summary>
    public static bool Covers(IReadOnlyCollection<string> held, IEnumerable<string> wanted) => held.Contains(All) || wanted.All(held.Contains);
}
