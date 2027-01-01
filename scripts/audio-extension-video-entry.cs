using System;
using System.IO;
using TV.Services.Persistence;

Environment.SetEnvironmentVariable("TV_DATA_ROOT", Path.Combine(args[0], "profile"));
AppPaths.EnsureCreated();
var checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
    checks++;
}
await AudioExtensionVideoRegressions.RunAsync(Check);
Console.WriteLine($"{checks} audio-extension video checks passed");
