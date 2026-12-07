using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using squareservice.pipeline.fourth.com.Services;

namespace tests.domain.pipelines.fourth.com.FourthSales;

public class WorkerOAuthKeyRingTests
{
    const string Active = "SquareOAuthStorage__ActiveKey", Key = "SquareOAuthStorage__Key_v1";
    static string Ring => "{\"" + Active + "\":\"v1\",\"" + Key + "\":\"" + Convert.ToBase64String(new byte[32]) + "\"}";

    [Test]
    public void ValidRingLoadsOnlyValidatedProcessVariables()
    {
        var env = new Dictionary<string,string>();
        WorkerOAuthKeyRing.Apply(Encoding.UTF8.GetBytes(Ring), _ => null, env.Add);
        Assert.That(env.Count, Is.EqualTo(2));
        Assert.That(env[Active], Is.EqualTo("v1"));
    }

    [TestCase("foreign")]
    [TestCase("conflict")]
    [TestCase("duplicate")]
    [TestCase("wrong-id")]
    [TestCase("short-key")]
    public void InvalidRingLeavesProcessUnchanged(string failure)
    {
        var json = failure switch {
            "foreign" => Ring[..^1] + ",\"PATH\":\"bad\"}",
            "duplicate" => Ring[..^1] + ",\"" + Active + "\":\"v1\"}",
            "wrong-id" => Ring.Replace(":\"v1\"", ":\"v2\""),
            "short-key" => Ring.Replace(Convert.ToBase64String(new byte[32]), "AAAA"),
            _ => Ring };
        int writes = 0;
        Assert.Throws<InvalidDataException>(() => WorkerOAuthKeyRing.Apply(Encoding.UTF8.GetBytes(json),
            name => failure == "conflict" && name == Key ? "different" : null, (_, _) => writes++));
        Assert.That(writes, Is.Zero);
    }
}
