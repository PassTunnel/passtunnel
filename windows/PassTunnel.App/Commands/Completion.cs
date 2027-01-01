using System.Text.RegularExpressions;

namespace PassTunnel.App.Commands;

/// `passtunnel completion powershell`. The commands and options come from the help, so that both always say the same. The ids are asked for when somebody
/// presses Tab.
internal static class Completion
{
    /// Runs in PowerShell 5.1 too, which every Windows has.
    public static string PowerShell { get; } = $$"""
        # The completion of passtunnel for PowerShell, from "passtunnel completion powershell".
        Register-ArgumentCompleter -Native -CommandName passtunnel, passtunnel.exe -ScriptBlock {
            param($word, $line, $cursor)
            $options = @{
        {{Rows(Help.Commands.Select(command => (command, Options(command))))}}
            }
            $words = @{
                'copy' = @('username', 'password', 'code')
                'secret' = @('password', 'totp')
                'set' = @({{List(Runner.Settable.Select(key => key + "="))}})
            }
            $short = @{ {{string.Join("; ", Invocation.Aliases.Select(alias => $"'{alias.Key}' = '{alias.Value}'"))}} }
            $withId = @({{List(Help.Commands.Where(command => Help.Synopsis(command).Contains("ID")))}})
            $withValue = @('--timeout', '-t', '--name', '-n', '--output', '-o', '--lines', '--type')
            $typed = @(); $isValue = $false
            foreach ($element in ($line.CommandElements | Select-Object -Skip 1)) {
                if ($element.Extent.EndOffset -ge $cursor) { break }
                $text = $element.Extent.Text
                if ($isValue) { $isValue = $false } elseif ($withValue -contains $text) { $isValue = $true } elseif ($typed.Count -eq 0 -or $text -notlike '-*') { $typed += $text }
            }
            if ($isValue) { return }
            $command = if ($typed.Count -gt 0) { if ($short.ContainsKey($typed[0])) { $short[$typed[0]] } else { $typed[0] } }
            $found = if ($typed.Count -eq 0) { @($options.Keys) + '--help' + '--version' }
                elseif ($word -like '-*') { $options[$command] }
                elseif ($command -eq 'help' -and $typed.Count -eq 1) { $options.Keys }
                elseif ($command -eq 'completion' -and $typed.Count -eq 1) { 'powershell' }
                elseif ($withId -contains $command -and $typed.Count -eq 1) { passtunnel list --quiet 2>$null }
                elseif ($words.ContainsKey($command) -and ($typed.Count -eq 2 -or $command -eq 'set')) { $words[$command] }
            $found | Where-Object { $_ -and $_.StartsWith($word, [StringComparison]::OrdinalIgnoreCase) } | Sort-Object -Unique |
                ForEach-Object { [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_) }
        }
        """.ReplaceLineEndings("\n");

    private static IEnumerable<string> Options(string command) =>
        Regex.Matches(Help.Synopsis(command), "--[a-z-]+").Select(match => match.Value).Append("--no-input").Append("--no-auth-prompt").Append("--help").Distinct();

    private static string Rows(IEnumerable<(string Command, IEnumerable<string> Options)> rows) =>
        string.Join('\n', rows.Select(row => $"        '{row.Command}' = @({List(row.Options)})"));

    private static string List(IEnumerable<string> words) => string.Join(", ", words.Select(word => $"'{word}'"));
}
