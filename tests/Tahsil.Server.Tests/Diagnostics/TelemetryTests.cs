using Tahsil.Application.Common;
using Tahsil.Server.Diagnostics;

namespace Tahsil.Server.Tests.Diagnostics;

[Trait("Requirement", "FND-44")]
public sealed class TelemetryTests
{
    [Fact]
    public void TheServiceVersion_IsTheReleaseVersion()
    {
        var version = TelemetryExtensions.ServiceVersion();

        // Of the build, whichever it is: a release sets its own, and must not fail here for it.
        version.ShouldMatch(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$");
        version.ShouldNotBe("0.0.0", "what it says when the build has none");
    }

    [Fact]
    public void TahsilsOwnSignals_AreNamedTahsil()
    {
        TahsilDiagnostics.Meter.Name.ShouldBe("Tahsil");
        TahsilDiagnostics.ActivitySource.Name.ShouldBe("Tahsil");
    }
}
