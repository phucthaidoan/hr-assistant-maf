// Zips a directory for `az webapp deploy --type zip`. Not a PowerShell Compress-Archive call:
// Windows PowerShell's ZipFile.CreateFromDirectory runs on .NET Framework, whose implementation
// still writes backslash-separated entry names on Windows - Linux App Service's extractor then
// tries to rsync a literal path containing "\" and fails ("failed to stat ...runtimes\win\...:
// Invalid argument"). .NET (Core)'s implementation was fixed to always use forward slashes, so
// running this as a plain `dotnet run` file-based app (not through PowerShell) sidesteps the bug
// entirely. Usage: dotnet run zip-for-deploy.cs <sourceDir> <destZipPath>
using System.IO.Compression;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: dotnet run zip-for-deploy.cs <sourceDir> <destZipPath>");
    return 1;
}

var (sourceDir, destZipPath) = (args[0], args[1]);
if (File.Exists(destZipPath))
{
    File.Delete(destZipPath);
}

ZipFile.CreateFromDirectory(sourceDir, destZipPath);
Console.WriteLine($"Zipped '{sourceDir}' -> '{destZipPath}'");
return 0;
