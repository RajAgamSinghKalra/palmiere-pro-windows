using System.Security.Cryptography;

namespace PalmierPro.Windows.Security;

public sealed class PairingTokenStore
{
    private readonly string _path;
    private readonly byte[] _token;
    private readonly ILogger<PairingTokenStore> _logger;

    public PairingTokenStore(Infrastructure.LocalPaths paths, ILogger<PairingTokenStore> logger)
    {
        _path = paths.PairingToken;
        _logger = logger;
        _token = LoadOrCreate();
    }

    public string DisplayToken => Convert.ToHexString(_token).ToLowerInvariant();

    public bool Validate(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        try
        {
            var supplied = Convert.FromHexString(candidate.Trim());
            return supplied.Length == _token.Length && CryptographicOperations.FixedTimeEquals(supplied, _token);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private byte[] LoadOrCreate()
    {
        if (File.Exists(_path))
        {
            var protectedBytes = File.ReadAllBytes(_path);
            _logger.LogInformation("Loaded the DPAPI-protected pairing credential");
            return ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
        }

        var token = RandomNumberGenerator.GetBytes(32);
        var protectedToken = ProtectedData.Protect(token, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_path, protectedToken);
        _logger.LogInformation("Created a DPAPI-protected pairing credential");
        return token;
    }
}
