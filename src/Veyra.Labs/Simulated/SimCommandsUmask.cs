namespace Veyra.Labs.Simulated;

public sealed partial class SimCommands
{
    /// <summary>What new files and folders do not get, as Ubuntu starts out. Rocky Linux keeps its own for every login.</summary>
    private int _mask = SimMachine.Octal("022");

    private Result UbuntuUmask(List<string> args)
    {
        var octal = Convert.ToString(_mask, 8).PadLeft(4, '0');
        switch (args)
        {
            case []: return new Result(octal + "\n");
            case ["-S"]: return new Result(string.Join(',', "ugo".Select((who, i) => $"{who}={string.Concat("rwx".Where((_, bit) => (_mask >> (2 - i) * 3 & 4 >> bit) == 0))}")) + "\n");
            case [var value]:
                if (SimMachine.ParseUmask(value, _mask) is not { } next) return Fail($"bash: umask: {value}: {(value.All(char.IsAsciiDigit) ? "octal number out of range" : "invalid symbolic mode operator")}");
                _mask = next;
                return new Result("");
            default: return Fail("bash: umask: usage: umask [-p] [-S] [mode]", 2);
        }
    }
}
