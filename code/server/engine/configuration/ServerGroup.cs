using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;

namespace TGame;

public sealed record ServerProcess(ProcessType Type, int ChannelId)
{
    private const int ChannelBits = 22;
    public const int MaxChannelId = (1 << ChannelBits) - 1;

    public string Role => Type.ToString();
    public string Name => FormatName(Role, ChannelId);

    // 高 10 位是进程类型，低 22 位是从 1 起算的实例编号。
    public uint ProcessId
    {
        get
        {
            if (!Enum.IsDefined(Type) || (uint)Type > (uint.MaxValue >> ChannelBits))
            {
                throw new ArgumentOutOfRangeException(nameof(Type));
            }

            ValidateChannel(ChannelId);
            return ((uint)Type << ChannelBits) | (uint)ChannelId;
        }
    }

    private static void ValidateChannel(int channelId)
    {
        if (channelId is < 1 or > MaxChannelId)
        {
            throw new ArgumentOutOfRangeException(nameof(channelId));
        }
    }

    public static string FormatName(string role, int channelId)
    {
        ValidateChannel(channelId);
        return role + channelId.ToString(CultureInfo.InvariantCulture);
    }

    public static ProcessType ParseType(string role)
    {
        if (!Enum.TryParse<ProcessType>(role, out var type) || !Enum.IsDefined(type) || type.ToString() != role)
        {
            throw new InvalidDataException($"Unknown process type {role}.");
        }

        return type;
    }

    public static ServerProcess Parse(string role, string channel)
    {
        var type = ParseType(role);
        if (!TryParseChannel(channel, out int number))
        {
            throw new InvalidDataException($"Invalid channel number {channel}.");
        }

        return new ServerProcess(type, number);
    }

    private static bool TryParseChannel(ReadOnlySpan<char> channel, out int number)
    {
        return int.TryParse(channel, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            number is >= 1 and <= MaxChannelId && channel[0] != '0' && char.IsAsciiDigit(channel[^1]);
    }

    public static ServerProcess Parse(string name)
    {
        if (!TryParse(name, out var process))
        {
            throw new InvalidDataException($"Invalid process instance {name}.");
        }

        return process;
    }

    public static bool TryParse(string name, out ServerProcess process)
    {
        process = null!;
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        int start = name.Length;
        while (start > 0 && char.IsAsciiDigit(name[start - 1]))
        {
            start--;
        }

        var role = name[..start];
        if (!Enum.TryParse<ProcessType>(role, out var type) ||
            !Enum.IsDefined(type) ||
            type.ToString() != role ||
            !TryParseChannel(name.AsSpan(start), out int number) ||
            FormatName(role, number) != name)
        {
            return false;
        }

        process = new ServerProcess(type, number);
        return true;
    }
}

public sealed class ServerGroup
{
    public const string SectionName = "processes";

    private readonly Dictionary<ProcessType, int> configuredCounts = new();
    public IReadOnlyList<ServerProcess> Processes { get; }

    public int GetStartupMinimum(ProcessType type) => configuredCounts[type];

    public ServerGroup(IReadOnlyDictionary<ProcessType, int> counts)
    {
        var processes = new List<ServerProcess>();
        var types = Enum.GetValues<ProcessType>();
        if (counts.Count != types.Length)
        {
            throw new InvalidDataException("Specify the count of every process type, including disabled types (0).");
        }

        foreach (var type in types)
        {
            if (!counts.TryGetValue(type, out int count) || count is < 0 or > ServerProcess.MaxChannelId)
            {
                throw new InvalidDataException($"Invalid or missing process count for {type}.");
            }

            configuredCounts.Add(type, count);
            for (int index = 0; index < count; index++)
            {
                var process = new ServerProcess(type, index + 1);
                processes.Add(process);
            }
        }

        if (processes.Count == 0)
        {
            throw new InvalidDataException("The server group must contain at least one process.");
        }

        Processes = processes.AsReadOnly();
    }

    public ServerGroup(IReadOnlyDictionary<string, int> counts)
        : this((counts ?? throw new InvalidDataException("Missing processes configuration."))
            .ToDictionary(pair => ServerProcess.ParseType(pair.Key), pair => pair.Value))
    {
    }

    public static ServerGroup Load(string path) => new ServerConfiguration(path).Group;
}
