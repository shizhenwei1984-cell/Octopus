using System.Diagnostics;
using System.Reflection;
using Octopus.App.Services;
if(args.Length==2 && args[0]=="child")
{
    var dir=Path.GetFullPath(args[1]);
    Console.WriteLine(File.ReadAllText(Path.Combine(args[1],"marker")));
    Console.WriteLine(dir);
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
        var equal=LaunchPathIdentity.Same(x,lines[1],child);
        Console.WriteLine($"input=[{x}] parentPrediction=[{resolved}] child=[{lines[1]}] predictedMarker={predicted} childMarker={lines[0]} equalsChild={equal}");
        if(!equal||predicted!=lines[0])failed++;
    }
    return failed==0?0:1;
}finally{Environment.CurrentDirectory=original;Directory.Delete(temp,true);}
