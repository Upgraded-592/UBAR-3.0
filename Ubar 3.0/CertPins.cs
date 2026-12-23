using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Ubar3;

/// <summary>
/// Trust-on-first-use pins for device TLS certificates that no public CA signs (Bambu printers).
/// One "key sha256hex" line per device in a plain file in the state folder, so pins never travel
/// with settings exports or workspace profiles. No dependencies, so it can be tested on its own.
/// </summary>
internal static class CertPins
{
    public enum Result { Match, FirstUse, Changed, WrongName }

    /// <summary>
    /// TLS server check for a device: the certificate's CN must equal <paramref name="expectedName"/>
    /// and the certificate must match the pin for <paramref name="key"/> (or be the first seen).
    /// </summary>
    public static Result CheckServerCert(System.Security.Cryptography.X509Certificates.X509Certificate? cert,
        string expectedName, string file, string key, out string sha256Hex)
    {
        sha256Hex = "";
        if (cert is not System.Security.Cryptography.X509Certificates.X509Certificate2 c
            || c.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false) != expectedName)
            return Result.WrongName;
        sha256Hex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(c.RawData));
        return Check(file, key, sha256Hex);
    }

    public static Result Check(string file, string key, string sha256Hex)
    {
        if (!Read(file).TryGetValue(key, out var pinned)) return Result.FirstUse;
        return string.Equals(pinned, sha256Hex, StringComparison.OrdinalIgnoreCase) ? Result.Match : Result.Changed;
    }

    public static void Save(string file, string key, string sha256Hex)
    {
        var pins = Read(file);
        pins[key] = sha256Hex;
        Write(file, pins);
    }

    /// <summary>Removes the pin, so the next connection trusts whatever certificate the device shows.</summary>
    public static bool Forget(string file, string key)
    {
        var pins = Read(file);
        if (!pins.Remove(key)) return false;
        Write(file, pins);
        return true;
    }

    private static Dictionary<string, string> Read(string file)
    {
        var pins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(file)) return pins;
        foreach (var line in File.ReadAllLines(file))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Length > 0) pins[parts[0]] = parts[1];
        }
        return pins;
    }

    private static void Write(string file, Dictionary<string, string> pins)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // Temp file then replace: a crash mid-write must not leave an empty file, which would silently re-trust on first use.
        File.WriteAllLines(file + ".tmp", pins.Select(p => $"{p.Key} {p.Value}"));
        File.Move(file + ".tmp", file, overwrite: true);
    }
}
