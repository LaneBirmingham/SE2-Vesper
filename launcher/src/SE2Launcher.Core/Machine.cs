using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32;

namespace SE2Launcher.Core;

public sealed record RunningProcess(int Pid, DateTimeOffset? StartedAt);

/// <summary>Everything the checks read from the PC, so tests can stand in a fake one.</summary>
public interface IMachine
{
    string? Env(string name);

    /// <summary>A REG_SZ value; <paramref name="key"/> starts with HKCU\ or HKLM\.</summary>
    string? RegistryString(string key, string value);

    string LocalAppData { get; }

    string RoamingAppData { get; }

    IReadOnlyList<RunningProcess> Processes(string name);

    bool IsAlive(int pid);

    /// <summary>The bytes of a named shared-memory block, or null when nobody has created it.</summary>
    byte[]? ReadSharedMemory(string name, int size);

    DateTimeOffset Now { get; }
}

public sealed class RealMachine : IMachine
{
    public string? Env(string name) => Environment.GetEnvironmentVariable(name);

    public string? RegistryString(string key, string value)
    {
        try
        {
            int slash = key.IndexOf('\\');
            RegistryKey hive = key[..slash].ToUpperInvariant() switch
            {
                "HKCU" => Registry.CurrentUser,
                "HKLM" => Registry.LocalMachine,
                _ => throw new ArgumentException($"unknown hive in {key}"),
            };
            using var k = hive.OpenSubKey(key[(slash + 1)..]);
            return k?.GetValue(value) as string;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public string RoamingAppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    public IReadOnlyList<RunningProcess> Processes(string name)
    {
        var list = new List<RunningProcess>();
        foreach (var p in Process.GetProcessesByName(name))
        {
            using (p)
            {
                DateTimeOffset? started = null;
                try
                {
                    started = p.StartTime;
                }
                catch (Exception)
                {
                    // access denied or exited: keep the process without a start time
                }
                list.Add(new RunningProcess(p.Id, started));
            }
        }
        return list;
    }

    public bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public byte[]? ReadSharedMemory(string name, int size)
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            using var view = mmf.CreateViewAccessor(0, size, MemoryMappedFileAccess.Read);
            var bytes = new byte[size];
            view.ReadArray(0, bytes, 0, size);
            return bytes;
        }
        catch (Exception e) when (e is FileNotFoundException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public DateTimeOffset Now => DateTimeOffset.Now;
}
