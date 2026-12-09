using System.Reflection;
using Upton.Pdm.Application;
using Xunit;

namespace Upton.Pdm.Api.Tests;

public sealed class CalculatorReportPdfTests
{
    private const string Fixture = """
        <div xmlns="http://www.w3.org/1999/xhtml" class="cycle-time-print gs-report" onload="marker()">
          <table class="ct-paper-pages"><thead><tr><td><header class="ct-paper-header">
            <img src="https://report.invalid/logo.svg" onerror="marker()" />
          </header></td></tr></thead><tbody><tr><td><article class="ct-paper">
            <div class="gs-charts" style="--gs-axis-gutter: 5ch">
              <svg xmlns="http://www.w3.org/2000/svg">
                <defs><pattern id="ctplot1" width="6" height="6" patternUnits="userSpaceOnUse" /></defs>
                <rect fill="url(#ctplot1)" stroke="url(https://report.invalid/chart.svg)" />
              </svg>
            </div>
            <p style="background-image:url(https://report.invalid/background.svg)">&lt;script&gt;visible text&lt;/script&gt;</p>
          </article></td></tr></tbody></table>
        </div>
        """;
    private static readonly MethodInfo Builder = typeof(Program).Assembly.GetType("Upton.Pdm.Api.CalculatorPdfRenderer", true)!
        .GetMethod("BuildDocument", BindingFlags.Static | BindingFlags.NonPublic)!;

    [Fact]
    public void RendererKeepsPrintLayoutAndExcludesClientCodeAndExternalReferences()
    {
        var html = Assert.IsType<string>(Builder.Invoke(null, [Fixture]));
        Assert.Contains("default-src 'none'", html);
        Assert.Contains("img-src data:", html);
        Assert.Contains("data:image/svg+xml;base64,", System.Net.WebUtility.HtmlDecode(html));
        Assert.Contains("--gs-axis-gutter:5ch", html);
        Assert.Contains("fill=\"url(#ctplot1)\"", html);
        Assert.Contains("&lt;script&gt;visible text&lt;/script&gt;", html);
        Assert.DoesNotContain("report.invalid", html);
        Assert.DoesNotContain("marker()", html);
        Assert.DoesNotContain("<script>", html);
    }

    [Theory]
    [InlineData("<!DOCTYPE div [<!ENTITY file SYSTEM 'file:///report.xml'>]>")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<foreignObject xmlns='http://www.w3.org/2000/svg'/>")]
    [InlineData("<div>")]
    public void RendererRejectsActiveElementsAndMalformedXml(string input)
    {
        var markup = input.StartsWith("<!DOCTYPE", StringComparison.Ordinal)
            ? input + Fixture
            : Fixture.Replace("</article>", input + "</article>", StringComparison.Ordinal);
        var error = Assert.Throws<TargetInvocationException>(() => Builder.Invoke(null, [markup]));
        Assert.IsType<PdmRuleException>(error.InnerException);
    }
}
