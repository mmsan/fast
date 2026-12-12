# Shared by the open build and the formal publisher. Does not search PATH.
function Assert-FastPublisherExecutable {
    param([string]$Path, [string]$Label, [string]$ExpectedName)
    if ($Path -notmatch '^[A-Za-z]:\\' -or $Path.Substring(2).Contains(':')) {
        throw "$Label requires an absolute local executable path."
    }
    $path = [IO.Path]::GetFullPath($Path)
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($path)).DriveType -ne [IO.DriveType]::Fixed -or
        [IO.Path]::GetExtension($path) -ine '.exe' -or
        ($ExpectedName -and [IO.Path]::GetFileName($path) -ine $ExpectedName)) {
        throw "$Label has an invalid local executable path: $path"
    }
    $item = [IO.FileInfo]::new($path)
    if (!$item.Exists) { throw "$Label executable is missing: $path" }
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$Label executable is redirected: $path" }
    for ($parent = $item.Directory; $parent; $parent = $parent.Parent) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$Label executable path is redirected: $($parent.FullName)" }
    }
    return $path
}

function Resolve-FastPublisherMSBuild {
    param([string]$Path)
    if ($Path) { return Assert-FastPublisherExecutable $Path 'MSBuild' 'MSBuild.exe' }
    $programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFilesX86)
    if (!$programFiles) { throw 'Windows Program Files (x86) is unavailable for Visual Studio discovery.' }
    $vswhere = Assert-FastPublisherExecutable (Join-Path $programFiles 'Microsoft Visual Studio\Installer\vswhere.exe') 'Visual Studio Installer' 'vswhere.exe'
    $matches = @(& $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\Current\Bin\MSBuild.exe')
    if ($LASTEXITCODE -ne 0 -or $matches.Count -ne 1) {
        throw 'Visual Studio Installer did not find MSBuild. Install the .NET Framework 4.8 build tools or pass a reviewed absolute MSBuild path.'
    }
    return Assert-FastPublisherExecutable $matches[0] 'MSBuild' 'MSBuild.exe'
}
