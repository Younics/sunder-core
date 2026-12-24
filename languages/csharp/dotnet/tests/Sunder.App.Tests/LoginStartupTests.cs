using System.Xml.Linq;
using Sunder.App.Services;
using Xunit;

namespace Sunder.App.Tests;

public sealed class LoginStartupTests
{
    [Theory]
    [InlineData("--background")]
    [InlineData("--open-at-login")]
    public void RegistrationsKeepTheExecutableAndModeSeparate(string argument)
    {
        const string binary = "/Applications/Research & Development/Sunder.app/Contents/MacOS/Sunder.App";
        var job = XElement.Parse(LoginStartup.LaunchAgent(binary, argument));
        Assert.Equal([binary, argument], job.Descendants("array").Single().Elements("string").Select(e => e.Value));
        Assert.Equal("true", job.Descendants("key").Single(e => e.Value == "RunAtLoad").ElementsAfterSelf().First().Name.LocalName);
        Assert.DoesNotContain(job.Descendants("key"), key => key.Value == "KeepAlive");
        var desktop = LoginStartup.DesktopEntry("/home/One User/$apps/100%/Sunder.AppImage", argument);
        Assert.Contains("Exec=\"/home/One User/\\\\$apps/100%%/Sunder.AppImage\" " + argument, desktop);
        Assert.Equal("\"C:\\Sunder App\\Sunder.App.exe\" " + argument,
            LoginStartup.WindowsCommand(@"C:\Sunder App\Sunder.App.exe", argument));
    }
}
