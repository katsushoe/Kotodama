using System.Xml.Linq;
using FluentAssertions;
using Kotodama.Tray;
using Xunit;

namespace Kotodama.Tests;

public sealed class InstallerDefinitionTests
{
    private static readonly string PackagePath = Path.Combine(AppContext.BaseDirectory, "installer", "Package.wxs");

    [Fact]
    public void Package_UsesRequiredManufacturer()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");

        document.Descendants(wix + "Package").Single()
            .Attribute("Manufacturer")?.Value.Should().Be("Akatsukisoft");
    }

    [Fact]
    public void Package_AllowsReinstallingSameVersionBuilds()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");

        var majorUpgrade = document.Descendants(wix + "MajorUpgrade").Single();
        majorUpgrade.Attribute("AllowSameVersionUpgrades")?.Value.Should().Be("yes");
        majorUpgrade.Attribute("Schedule")?.Value.Should().Be("afterInstallInitialize");
    }

    [Fact]
    public void Package_InstallsForCurrentUserWithoutServiceOrMachinePath()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        document.Descendants(wix + "Package").Single().Attribute("Scope")?.Value.Should().Be("perUser");
        document.Descendants(wix + "ServiceInstall").Should().BeEmpty();
        document.Descendants(wix + "ServiceControl").Should().BeEmpty();
        document.Descendants(wix + "Environment").Single().Attribute("System")?.Value.Should().Be("no");
    }

    [Fact]
    public void Package_RegistersLogonStartThroughConfigureInsteadOfRunKey()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        XElement Action(string id) => document.Descendants(wix + "CustomAction")
            .Single(element => (string?)element.Attribute("Id") == id);
        XElement Sequence(string id) => document.Descendants(wix + "Custom")
            .Single(element => (string?)element.Attribute("Action") == id);

        document.Descendants(wix + "RegistryValue").Select(element => (string?)element.Attribute("Key"))
            .Should().NotContain(key => key!.EndsWith(@"CurrentVersion\Run"));
        Action("ConfigureClients").Attribute("ExeCommand")?.Value.Should().EndWith("configure all");
        Action("ConfigureClients").Attribute("Impersonate")?.Value.Should().Be("yes");
        Sequence("ConfigureClients").Attribute("Condition")?.Value.Should().Be("NOT REMOVE~=\"ALL\"");
        Action("UnconfigureClients").Attribute("ExeCommand")?.Value.Should().EndWith("unconfigure all");
        Sequence("UnconfigureClients").Attribute("Condition")?.Value.Should().Contain("NOT UPGRADINGPRODUCTCODE");
    }

    [Fact]
    public void Package_StopsTrayGracefullyBeforeFileValidation()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        var action = document.Descendants(wix + "CustomAction")
            .Single(element => (string?)element.Attribute("Id") == "StopTray");
        action.Attribute("Property")?.Value.Should().Be("KOTODAMA_PREVIOUS_TRAY");
        action.Attribute("ExeCommand")?.Value.Should().Be("--stop");
        action.Attribute("Impersonate")?.Value.Should().Be("yes");
        document.Descendants(wix + "Custom")
            .Single(element => (string?)element.Attribute("Action") == "StopTray")
            .Attribute("Before")?.Value.Should().Be("InstallValidate");
    }

    [Fact]
    public void Package_WhenInstallDirectoryChanges_StopsTrayAtPreviousLocation()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        document.Descendants(wix + "Property")
            .Single(element => (string?)element.Attribute("Id") == "KOTODAMA_PREVIOUS_TRAY")
            .Attribute("Value")?.Value.Should().Be(@"C:\Kotodama\bin\Kotodama.Tray.exe");
        var search = document.Descendants(wix + "Property")
            .Single(element => (string?)element.Attribute("Id") == "KOTODAMA_PREVIOUS_INSTALLFOLDER")
            .Element(wix + "RegistrySearch")!;
        search.Attribute("Root")?.Value.Should().Be("HKCU");
        search.Attribute("Key")?.Value.Should().Be(InstallLocation.RegistryKeyPath);
        search.Attribute("Name")?.Value.Should().Be(InstallLocation.RegistryValueName);
        var setTray = document.Descendants(wix + "SetProperty")
            .Single(element => (string?)element.Attribute("Id") == "KOTODAMA_PREVIOUS_TRAY");
        setTray.Attribute("Value")?.Value.Should().Be(@"[KOTODAMA_PREVIOUS_INSTALLFOLDER]bin\Kotodama.Tray.exe");
        setTray.Attribute("After")?.Value.Should().Be("AppSearch");
    }

    [Fact]
    public void Package_RecordsInstallDirectoryAndReusesItForLaterInstalls()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        XElement Value(string name) => document.Descendants(wix + "RegistryValue")
            .Single(element => (string?)element.Attribute("Name") == name);

        var current = Value(InstallLocation.RegistryValueName);
        current.Attribute("Root")?.Value.Should().Be("HKCU");
        current.Attribute("Key")?.Value.Should().Be(InstallLocation.RegistryKeyPath);
        current.Attribute("Value")?.Value.Should().Be("[INSTALLFOLDER]");
        current.Parent?.Attribute("Permanent").Should().BeNull();
        var last = Value("LastInstallDirectory");
        last.Attribute("Key")?.Value.Should().Be(InstallLocation.RegistryKeyPath);
        last.Attribute("Value")?.Value.Should().Be("[INSTALLFOLDER]");
        last.Parent?.Attribute("Permanent")?.Value.Should().Be("yes");
        var reuse = document.Descendants(wix + "SetProperty")
            .Single(element => (string?)element.Attribute("Id") == "INSTALLFOLDER");
        reuse.Attribute("Value")?.Value.Should().Be("[KOTODAMA_LAST_INSTALLFOLDER]");
        reuse.Attribute("Condition")?.Value.Should().Contain("NOT INSTALLFOLDER");
        reuse.Attribute("Sequence")?.Value.Should().Be("both");
        var features = document.Descendants(wix + "ComponentRef").Select(element => (string?)element.Attribute("Id"));
        features.Should().Contain(["InstallLocation", "RememberInstallLocation"]);
    }

    [Fact]
    public void Package_InstallsOnePreservedCanonicalConfigurationFile()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        var component = document.Descendants(wix + "Component")
            .Single(element => (string?)element.Attribute("Id") == "KotodamaConfiguration");

        component.Attribute("Permanent")?.Value.Should().Be("yes");
        component.Attribute("NeverOverwrite")?.Value.Should().Be("yes");
        component.Element(wix + "File")?.Attribute("Source")?.Value.Should().Be(@"installer\kotodama.json");
        component.Element(wix + "File")?.Attribute("Name")?.Value.Should().Be("kotodama.json");
        component.Element(wix + "File")?.Attribute("KeyPath")?.Value.Should().Be("yes");
        document.Descendants(wix + "ComponentRef")
            .Should().ContainSingle(element => (string?)element.Attribute("Id") == "KotodamaConfiguration");
    }

    [Fact]
    public void Package_WhenInstalledWithUi_StartsTrayAfterExecution()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        var action = document.Descendants(wix + "CustomAction")
            .Single(element => (string?)element.Attribute("Id") == "StartTray");
        action.Attribute("ExeCommand")?.Value.Should().Contain("Kotodama.Tray.exe").And.Contain("--skip-startup-update");
        action.Attribute("Execute")?.Value.Should().Be("immediate");
        action.Attribute("Impersonate")?.Value.Should().Be("yes");
        action.Attribute("Return")?.Value.Should().Be("asyncNoWait");
        var custom = document.Descendants(wix + "Custom")
            .Single(element => (string?)element.Attribute("Action") == "StartTray");
        custom.Parent?.Name.Should().Be(wix + "InstallUISequence");
        custom.Attribute("After")?.Value.Should().Be("ExecuteAction");
        custom.Attribute("Condition")?.Value.Should().Contain("NOT REMOVE~=\"ALL\"").And.Contain("KOTODAMA_START_TRAY=\"1\"");
        document.Descendants(wix + "Property")
            .Single(element => (string?)element.Attribute("Id") == "KOTODAMA_START_TRAY")
            .Attribute("Value")?.Value.Should().Be("1");
    }

    [Fact]
    public void Package_WhenUpdatedWithUiOffSystemDrive_StopsOnceBeforeExecution()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        var action = document.Descendants(wix + "CustomAction")
            .Single(element => (string?)element.Attribute("Id") == "BlockInteractiveUpdateOffSystemDrive");
        action.Attribute("Error")?.Value.Should().Contain("1926").And.Contain("/passive").And.Contain("[OriginalDatabase]");
        var custom = document.Descendants(wix + "Custom")
            .Single(element => (string?)element.Attribute("Action") == "BlockInteractiveUpdateOffSystemDrive");
        custom.Parent?.Name.Should().Be(wix + "InstallUISequence");
        custom.Attribute("After")?.Value.Should().Be("CostFinalize");
        custom.Attribute("Condition")?.Value.Should()
            .Contain("Installed OR WIX_UPGRADE_DETECTED")
            .And.Contain("NOT REMOVE~=\"ALL\"")
            .And.Contain("NOT (INSTALLFOLDER ~<< WindowsVolume)")
            .And.Contain("NOT KOTODAMA_ALLOW_INTERACTIVE_UPDATE");
        document.Descendants(wix + "InstallExecuteSequence").Descendants(wix + "Custom")
            .Should().NotContain(element => (string?)element.Attribute("Action") == "BlockInteractiveUpdateOffSystemDrive");
    }

    [Fact]
    public void InstallScript_WhenUpdatingFromTray_SuppressesInstallerTrayStart()
    {
        StartupUpdate.InstallScript.Should().Contain("'KOTODAMA_START_TRAY=0'")
            .And.Contain("'--skip-startup-update'");
    }

    [Fact]
    public void RestartManager_WhenInstallingOrUpdating_IsDisabled()
    {
        var document = XDocument.Load(PackagePath);
        var wix = XNamespace.Get("http://wixtoolset.org/schemas/v4/wxs");
        document.Descendants(wix + "Property")
            .Single(element => (string?)element.Attribute("Id") == "MSIRESTARTMANAGERCONTROL")
            .Attribute("Value")?.Value.Should().Be("Disable");
        StartupUpdate.InstallScript.Should().Contain("'MSIRESTARTMANAGERCONTROL=Disable'");
    }

    [Fact]
    public void InstallScript_WhenInstallerIsSlow_WaitsForItAndStillRestartsTheTray()
    {
        var script = StartupUpdate.InstallScript;
        var slow = script.IndexOf("WaitForExit(600000)", StringComparison.Ordinal);
        var limit = script.IndexOf("WaitForExit(14400000)", StringComparison.Ordinal);

        slow.Should().BeGreaterThan(0);
        limit.Should().BeGreaterThan(slow);
        script.IndexOf("$restart = $false", StringComparison.Ordinal).Should().BeGreaterThan(limit);
        script.Should().Contain("'.slow.txt'");
    }
}
