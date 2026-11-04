using System;
using System.Security.Cryptography;
using System.Text;

namespace web.pipeline.fourth.com.Models;

public sealed class SapDemoAccessOptions
{
    public bool Enabled { get; set; }
    public string CodeHash { get; set; } = "";

    public bool Matches(string code)
    {
        if (!Enabled || !SapAccessCodeRules.IsValid(code) || string.IsNullOrWhiteSpace(CodeHash)) return false;
        try
        {
            var expected = Convert.FromHexString(CodeHash);
            var actual = SHA256.HashData(Encoding.UTF8.GetBytes(SapAccessCodeRules.Normalize(code)));
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
