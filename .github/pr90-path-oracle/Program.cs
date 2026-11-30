using System.Diagnostics;
using System.Reflection;
using Octopus.App.Services;
if(args.Length==2 && args[0]=="child")
{
    var dir=Path.GetFullPath(args[1]);
    var markerPath = Path.Combine(args[1], "marker");
    Console.WriteLine(File.ReadAllText(markerPath));
    Console.WriteLine(dir);
    Console.WriteLine(Path.GetDirectoryName(Path.GetFullPath(markerPath)));
    return 0;
}
var temp=Directory.CreateTempSubdirectory("account-path-oracle").FullName;
var original=Environment.CurrentDirectory;
try{
    string Mk(string path,string marker) { Directory.CreateDirectory(path); File.WriteAllText(Path.Combine(path,"marker"),marker);return path;}
    var parent=Mk(Path.Combine(temp,"parent"),"parent");var child=Mk(Path.Combine(temp,"child"),"child");
    Mk(Path.Combine(parent,"relative"),"parent-relative");Mk(Path.Combine(child,"relative"),"child-relative");
    var nominal=Mk(Path.Combine(child,"nominal"),"normal");
    if(!OperatingSystem.IsWindows()){Mk(nominal+" ","spaced");Mk(nominal+".","dotted");}
    Environment.CurrentDirectory=parent;
    List<string> inputs=["relative","nominal ","nominal."];
    if(OperatingSystem.IsWindows()){
        
        inputs.Add(Path.GetPathRoot(parent)![..2]+"relative");
        inputs.Add(child[2..]+@"\relative");
        var extended=@"\\?\"+nominal;
        Mk(extended+" ","literal-space");
        Mk(extended+".","literal-dot");
        inputs.AddRange([extended,extended+" ",extended+".",nominal,nominal+" ",nominal+"."]);

        Console.WriteLine("filesystem="+new DriveInfo(Path.GetPathRoot(parent)!).DriveFormat);
    }
    int failed=0;
    foreach(var x in inputs){
        var psi=new ProcessStartInfo("dotnet"){UseShellExecute=false,WorkingDirectory=child,RedirectStandardOutput=true,RedirectStandardError=true};
        psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location); psi.ArgumentList.Add("child");psi.ArgumentList.Add(x);
        using var proc=Process.Start(psi)!;var text=proc.StandardOutput.ReadToEnd().TrimEnd('\r','\n');var error=proc.StandardError.ReadToEnd();proc.WaitForExit();
        if(proc.ExitCode!=0){Console.WriteLine($"child exited {proc.ExitCode} {error}");failed++;continue;}
        var lines=text.Split('\n').Select(l=>l.TrimEnd('\r')).ToArray();
        var resolved=LaunchPathIdentity.Resolve(x,child);
        var predictionFile=Path.Combine(resolved,"marker");
        var predicted=File.Exists(predictionFile)?File.ReadAllText(predictionFile):"<absent>";
        var sameBare = LaunchPathIdentity.Same(x, lines[1], child);
        var sameJoined = LaunchPathIdentity.Same(x, lines[2], child);
        var sameOrdinaryNominal = LaunchPathIdentity.Same(x, nominal, child);
        var sameNominal = OperatingSystem.IsWindows() && x.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? LaunchPathIdentity.Same(x, @"\\?\" + nominal, child)
            : sameOrdinaryNominal;
        Console.WriteLine($"input=[{x}] parentPrediction=[{resolved}] bareDirectory=[{lines[1]}] joinedDirectory=[{lines[2]}] predictedMarker={predicted} childMarker={lines[0]} sameBare={sameBare} sameJoined={sameJoined} sameNominal={sameNominal} sameOrdinaryNominal={sameOrdinaryNominal}");
        if (!sameJoined || predicted != lines[0]) failed++;
    }
    if (OperatingSystem.IsWindows())
    {
        failed += JunctionCases.Run();
    }
    return failed==0?0:1;
}finally{Environment.CurrentDirectory=original;Directory.Delete(temp,true);}

static class JunctionCases
{
    public static int Run()
    {
        var root = Directory.CreateTempSubdirectory("account-path-junction-").FullName;
        var nominal = Path.Combine(root, "nominal");
        var target = Path.Combine(root, "target-A");
        var spaced = nominal + " ";
        var literal = @"\\?\" + spaced;
        try
        {
            WriteMarker(nominal, "nominal-control");
            WriteMarker(target, "junction-target-A");
            WriteMarker(literal, "literal-space-B");

            var failures = Observe("regular", root, "nominal", "nominal-control", nominal, target, spaced,
                expectNominal: true, expectTarget: false, expectSpaced: false);
            failures += Observe("regular", root, "nominal ", "literal-space-B", nominal, target, spaced,
                expectNominal: false, expectTarget: false, expectSpaced: true);
            failures += Observe("regular", root, literal, "literal-space-B", nominal, target, spaced,
                expectNominal: false, expectTarget: false, expectSpaced: null);

            DeleteMarkerDirectory(nominal);
            var cmd = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Arguments = "/d /v:off /c mklink /J \"%OCTOPUS_ORACLE_JUNCTION%\" \"%OCTOPUS_ORACLE_TARGET%\"",
            };
            cmd.Environment["OCTOPUS_ORACLE_JUNCTION"] = nominal;
            cmd.Environment["OCTOPUS_ORACLE_TARGET"] = target;
            var creation = Execute(cmd);
            Console.WriteLine($"junction-creation exit={creation.ExitCode} output={creation.Output.Trim()} error={creation.Error.Trim()}");
            var targetInfo = creation.ExitCode == 0 ? new DirectoryInfo(nominal).ResolveLinkTarget(true) : null;
            var reportedTarget = targetInfo?.FullName;
            if (reportedTarget?.StartsWith(@"\\?\", StringComparison.Ordinal) == true)
            {
                reportedTarget = reportedTarget[4..];
            }
            var valid = targetInfo is not null
                && File.GetAttributes(nominal).HasFlag(FileAttributes.ReparsePoint)
                && string.Equals(reportedTarget, target, StringComparison.OrdinalIgnoreCase);
            if (!valid)
            {
                Console.WriteLine($"junction-fixture-invalid expected=[{target}] actual=[{targetInfo?.FullName}]");
                return failures + 1;
            }

            failures += Observe("junction", root, "nominal", "junction-target-A", nominal, target, spaced,
                expectNominal: true, expectTarget: true, expectSpaced: false);
            failures += Observe("junction", root, "nominal ", "literal-space-B", nominal, target, spaced,
                expectNominal: false, expectTarget: false, expectSpaced: true);
            failures += Observe("junction", root, spaced, "literal-space-B", nominal, target, spaced,
                expectNominal: false, expectTarget: false, expectSpaced: true);
            failures += Observe("junction", root, literal, "literal-space-B", nominal, target, spaced,
                expectNominal: false, expectTarget: false, expectSpaced: null);
            Console.WriteLine($"junction-matrix failures={failures}");
            return failures;
        }
        finally
        {
            // Remove the link itself before cleaning its target. All cleanup calls are nonrecursive.
            if (Directory.Exists(nominal) && File.GetAttributes(nominal).HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(nominal, recursive: false);
            }
            else
            {
                DeleteMarkerDirectory(nominal);
            }
            DeleteMarkerDirectory(literal);
            DeleteMarkerDirectory(target);
            Directory.Delete(root, recursive: false);
        }
    }

    private static int Observe(string variant, string cwd, string raw, string expected,
        string nominal, string target, string spaced, bool expectNominal, bool expectTarget, bool? expectSpaced)
    {
        var child = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        child.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        child.ArgumentList.Add("child");
        child.ArgumentList.Add(raw);
        var observation = Execute(child);
        if (observation.ExitCode != 0)
        {
            Console.WriteLine($"junction-case={variant} raw=[{raw}] child-exit={observation.ExitCode} {observation.Error}");
            return 1;
        }

        var childLines = observation.Output.TrimEnd('\r', '\n').Split('\n');
        var actual = childLines[0].TrimEnd('\r');
        var joined = childLines[2].TrimEnd('\r');
        var prediction = LaunchPathIdentity.Resolve(raw, cwd);
        var markerPath = Path.Combine(prediction, "marker");
        var predicted = File.Exists(markerPath) ? File.ReadAllText(markerPath) : "<absent>";
        var sameJoined = LaunchPathIdentity.Same(raw, joined, cwd);
        var sameNominal = LaunchPathIdentity.Same(raw, nominal, cwd);
        var sameTarget = LaunchPathIdentity.Same(raw, target, cwd);
        var sameSpaced = LaunchPathIdentity.Same(raw, spaced, cwd);
        var pass = actual == expected && predicted == expected && sameJoined
            && sameNominal == expectNominal && sameTarget == expectTarget
            && (expectSpaced is null || sameSpaced == expectSpaced);
        Console.WriteLine($"junction-case={variant} raw=[{raw}] joined=[{joined}] prediction=[{prediction}] "
            + $"expected={expected} actual={actual} predicted={predicted} sameJoined={sameJoined} "
            + $"sameNominal={sameNominal}/{expectNominal} sameTargetA={sameTarget}/{expectTarget} "
            + $"sameOrdinarySpace={sameSpaced}/{expectSpaced?.ToString() ?? "diagnostic"} pass={pass}");
        return pass ? 0 : 1;
    }

    private static (int ExitCode, string Output, string Error) Execute(ProcessStartInfo start)
    {
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static void WriteMarker(string directory, string marker)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "marker"), marker);
    }

    private static void DeleteMarkerDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            File.Delete(Path.Combine(directory, "marker"));
            Directory.Delete(directory, recursive: false);
        }
    }
}
