using PanelOS.Windows.Management;

// Both modes must exit zero, without stdout on failure: Claude Code keeps the decision in the terminal.
if (args is [ClaudeUsageFile.StatusLineArgument])
    await ClaudeUsageFile.RunStatusLineAsync(Console.In, Console.Out,
        Path.Combine(AppContext.BaseDirectory, ClaudeUsageFile.FileName), DateTimeOffset.UtcNow);
else
    await ClaudeHookProtocol.RunAsync(Console.In, Console.Out);
