using System.Security.Cryptography;
using System.Text;

namespace FleetBench.Services;

public sealed class AgentTokenValidator
{
    private readonly (byte[] Token, string MachineId)[] _tokens;

    public AgentTokenValidator(IConfiguration configuration)
    {
        var configured = configuration["FLEET_BENCH_AGENT_TOKENS"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var entries = configured.Split(';');
            _tokens = new (byte[], string)[entries.Length];
            for (var i = 0; i < entries.Length; i++)
            {
                var parts = entries[i].Split('=', 2);
                var machineId = parts.Length == 2 ? parts[0].Trim() : string.Empty;
                var token = parts.Length == 2 ? parts[1].Trim() : string.Empty;
                if (machineId.Length == 0 || token.Length == 0)
                {
                    throw new InvalidOperationException("FLEET_BENCH_AGENT_TOKENS contains a malformed entry; expected machineId=token pairs separated by ';'.");
                }

                _tokens[i] = (Encoding.UTF8.GetBytes(token), machineId);
            }

            return;
        }

        var singleToken = configuration["FLEET_BENCH_AGENT_TOKEN"];
        var singleMachineId = configuration["FLEET_BENCH_AGENT_MACHINE_ID"];
        if (string.IsNullOrWhiteSpace(singleToken))
        {
            throw new InvalidOperationException("FLEET_BENCH_AGENT_TOKEN is required.");
        }

        if (string.IsNullOrWhiteSpace(singleMachineId))
        {
            throw new InvalidOperationException("FLEET_BENCH_AGENT_MACHINE_ID is required when FLEET_BENCH_AGENT_TOKENS is not set.");
        }

        _tokens = [(Encoding.UTF8.GetBytes(singleToken.Trim()), singleMachineId.Trim())];
    }

    public bool IsValid(HttpContext context) => TryGetMachineId(context, out _);

    public bool TryGetMachineId(HttpContext context, out string machineId)
    {
        machineId = string.Empty;
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var provided = Encoding.UTF8.GetBytes(header[7..].Trim());
        string? matched = null;
        foreach (var (token, mappedId) in _tokens)
        {
            if (CryptographicOperations.FixedTimeEquals(provided, token))
            {
                matched = mappedId;
            }
        }

        if (matched is null)
        {
            return false;
        }

        machineId = matched;
        return true;
    }
}

public sealed class OperatorAuth
{
    public string Username { get; }

    private readonly string _passwordHash;

    public OperatorAuth(IConfiguration configuration)
    {
        Username = configuration["FLEET_BENCH_OPERATOR_USER"]
            ?? throw new InvalidOperationException("FLEET_BENCH_OPERATOR_USER is required.");
        _passwordHash = configuration["FLEET_BENCH_OPERATOR_PASSWORD_HASH"]
            ?? throw new InvalidOperationException("FLEET_BENCH_OPERATOR_PASSWORD_HASH is required (bcrypt hash).");
    }

    public bool Verify(string? username, string? password)
    {
        if (username is null || password is null)
        {
            return false;
        }

        var userMatches = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(username),
            Encoding.UTF8.GetBytes(Username));

        return userMatches && BCrypt.Net.BCrypt.Verify(password, _passwordHash);
    }
}
