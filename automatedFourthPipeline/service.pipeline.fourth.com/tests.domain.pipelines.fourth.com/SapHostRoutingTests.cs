using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using web.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com;

public sealed class SapHostRoutingTests
{
    [TestCase("squaresap.store")]
    [TestCase("SQUARESAP.STORE:443")]
    [TestCase("www.squaresap.store")]
    public void RecognisesSapHosts(string host)
    {
        Assert.That(SapHostRouting.IsSapHost(new HostString(host)), Is.True);
    }

    [TestCase("squaretofourth.store")]
    [TestCase("localhost:5000")]
    [TestCase("square-sap.store")]
    public void DoesNotTreatOtherHostsAsSap(string host)
    {
        Assert.That(SapHostRouting.IsSapHost(new HostString(host)), Is.False);
    }

    [TestCase("/")]
    [TestCase("/sap")]
    [TestCase("/sap/requirements")]
    [TestCase("/Access/Login")]
    [TestCase("/health/ready")]
    [TestCase("/Home/Error")]
    [TestCase("/css/sap.css")]
    [TestCase("/js/sap.js")]
    [TestCase("/images/brand/sap.svg")]
    [TestCase("/lib/jquery-validation/dist/jquery.validate.js")]
    [TestCase("/favicon.ico")]
    [TestCase("/robots.txt")]
    public void AllowsSapPortalRoutes(string path)
    {
        Assert.That(SapHostRouting.IsAllowedPath(new PathString(path)), Is.True);
    }

    [TestCase("/Onboarding")]
    [TestCase("/ClientSetup")]
    [TestCase("/OauthLogin")]
    [TestCase("/oauthredirect/accept")]
    [TestCase("/Brands")]
    [TestCase("/HowTo")]
    [TestCase("/Identity/Account/Login")]
    public void RejectsNonSapPortalRoutes(string path)
    {
        Assert.That(SapHostRouting.IsAllowedPath(new PathString(path)), Is.False);
    }
}
