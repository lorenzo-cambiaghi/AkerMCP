# Builds the commit behind the Unity Package Manager git URL and, with -Push, publishes it as the
# `upm` branch and the `upm-vX.Y.Z` tag.
#
#   https://github.com/lorenzo-cambiaghi/AkerMCP.git#upm          follows every release
#   https://github.com/lorenzo-cambiaghi/AkerMCP.git#upm-v1.7.1   one release, pinned
#
# The package is plugins/unity, whose editor DLLs (AkerMcp.Shared/Client, Roslyn, MessagePack...) are
# built by copy-dlls and are not in git: a git URL pointing at main gives a package that does not
# compile. The `upm` branch holds the package alone, at its root, DLLs and .meta files included, as
# Unity requires of an immutable package.
#
# The working tree and the current branch are not touched: the tracked files are taken from the commit
# being released (-Source, HEAD by default), the DLLs are added as blobs from plugins/unity/Editor/Plugins,
# and the tree is written through a temporary index. The DLLs must have been built (copy-dlls) from the
# same Shared and Client sources as -Source, which copy-dlls records in .publish/build-commit.txt. Each
# version's commit has the previous `upm` commit as its parent, so the branch moves forward and a project
# that follows it updates.
#
# Usage:
#   .\upm-branch.ps1 -Version v1.7.1 -List        # build the commit and list the package, push nothing
#   .\upm-branch.ps1 -Version v1.7.1 -Push        # publish branch and tag on origin
#   .\upm-branch.ps1 -Version v1.7.1 -Push -Source v1.7.1             # the release tag's files, not HEAD's
#   .\upm-branch.ps1 -Version v1.7.1 -Push -Remote C:\some\bare.git   # try it against a local remote
#
# publish-release.ps1 calls it; -SkipUpm there leaves it out.

param(
    [Parameter(Mandatory = $true)][string]$Version,
    [switch]$Push,
    [switch]$List,
    [string]$Remote = "origin",
    [string]$Source = "HEAD"
)

$ErrorActionPreference = "Stop"
if ($Version -notmatch '^v\d+\.\d+\.\d+$') { throw "Version must look like v1.2.3 (got '$Version')" }
$repoRoot = $PSScriptRoot
$packagePath = "plugins/unity"
$dllFolder = Join-Path $repoRoot "plugins\unity\Editor\Plugins"
$stampFile = Join-Path $repoRoot ".publish\build-commit.txt"
$branch = "upm"
$tag = "upm-$Version"

function Invoke-Git {
    $output = & git -C $repoRoot @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed (exit $LASTEXITCODE)" }
    $output
}

# A blob from text, LF line endings, as git would store it.
function New-TextBlob([string]$text) {
    $file = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($file, ($text -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
        (Invoke-Git hash-object -w --no-filters '--' $file).Trim()
    }
    finally { Remove-Item $file -Force -ErrorAction SilentlyContinue }
}

# The .meta Unity wants for a plain file, with a GUID derived from its path so it is the same in every release.
function New-MetaBlob([string]$path) {
    $md5 = [Security.Cryptography.MD5]::Create()
    $guid = -join ($md5.ComputeHash([Text.Encoding]::UTF8.GetBytes("com.akermcp.unity/$path")) | ForEach-Object { $_.ToString("x2") })
    New-TextBlob "fileFormatVersion: 2`nguid: $guid`nTextScriptImporter:`n  externalObjects: {}`n  userData: `n  assetBundleName: `n  assetBundleVariant: `n"
}

# --- What goes in ------------------------------------------------------------

$packageJson = (Invoke-Git show "${Source}:$packagePath/package.json") -join "`n" | ConvertFrom-Json
$expected = $Version.TrimStart("v")
if ($packageJson.version -ne $expected) {
    throw "$packagePath/package.json at $Source says $($packageJson.version), not $expected."
}

$dlls = @(Get-ChildItem $dllFolder -Filter *.dll -ErrorAction SilentlyContinue)
if ($dlls.Count -eq 0) { throw "No DLLs in $($dllFolder): run copy-dlls (or build-package) first." }
foreach ($dll in $dlls) {
    if (-not (Test-Path "$($dll.FullName).meta")) { throw "$($dll.Name) has no .meta: Unity cannot import it from a package." }
}

# The DLLs belong to the sources being packaged: the .cs files come from -Source, and AkerMcp.Shared/Client
# built from other sources (a -SkipBuild after a checkout, a copy-dlls on another branch) may not compile
# against them, in a package the user cannot edit.
if (-not (Test-Path $stampFile)) {
    throw "No .publish/build-commit.txt: the DLLs were built before copy-dlls recorded their sources. Run copy-dlls."
}
$stamp = @(Get-Content $stampFile | Where-Object { $_.Trim() })
$builtFrom = $stamp[0].Trim()
if ($stamp.Count -gt 1) {
    throw "The DLLs were built with uncommitted changes in Shared/Client ($(($stamp | Select-Object -Skip 1) -join ', ')). Commit them and run copy-dlls."
}
foreach ($dir in @("Shared", "Client")) {
    $built = (Invoke-Git rev-parse "${builtFrom}:$dir").Trim()
    $released = (Invoke-Git rev-parse "${Source}:$dir").Trim()
    if ($built -ne $released) {
        throw "The DLLs were built from $($builtFrom.Substring(0, 8)), whose $dir differs from $($Source)'s. Run copy-dlls at $Source."
    }
}

# (mode, blob, path in the package) for every file.
$entries = New-Object System.Collections.Generic.List[object]
foreach ($line in (Invoke-Git ls-tree -r $Source '--' "$packagePath/")) {
    # "<mode> blob <hash>`t<path>"
    $meta, $path = $line -split "`t", 2
    $mode, $type, $hash = $meta -split " "
    if ($type -ne "blob") { continue }
    $entries.Add(@{ Mode = $mode; Hash = $hash; Path = $path.Substring($packagePath.Length + 1) })
}
foreach ($dll in $dlls) {
    foreach ($file in @($dll.FullName, "$($dll.FullName).meta")) {
        $hash = (Invoke-Git hash-object -w --no-filters '--' $file).Trim()
        $entries.Add(@{ Mode = "100644"; Hash = $hash; Path = "Editor/Plugins/" + [IO.Path]::GetFileName($file) })
    }
}

$license = (Invoke-Git rev-parse "${Source}:LICENSE").Trim()
$entries.Add(@{ Mode = "100644"; Hash = $license; Path = "LICENSE.md" })
$entries.Add(@{ Mode = "100644"; Hash = (New-MetaBlob "LICENSE.md"); Path = "LICENSE.md.meta" })
$readme = @"
# AkerMCP for Unity ($Version)

The Unity plugin of [AkerMCP](https://github.com/lorenzo-cambiaghi/AkerMCP), as a Unity Package Manager
package. Open **Window > AkerMcp** and click **Connect** next to your AI client.

This branch is generated by the release script from ``plugins/unity`` plus the editor DLLs that are built,
not committed. Do not edit it: changes go to ``main``.

Setup, tools and troubleshooting: https://github.com/lorenzo-cambiaghi/AkerMCP/blob/main/docs/setup.md
"@
$entries.Add(@{ Mode = "100644"; Hash = (New-TextBlob $readme); Path = "README.md" })
$entries.Add(@{ Mode = "100644"; Hash = (New-MetaBlob "README.md"); Path = "README.md.meta" })

# --- The commit --------------------------------------------------------------

$index = [IO.Path]::GetTempFileName()
Remove-Item $index
$cacheFile = [IO.Path]::GetTempFileName()
$previousIndex = $env:GIT_INDEX_FILE
try {
    $env:GIT_INDEX_FILE = $index
    $cacheInfo = ($entries | ForEach-Object { "$($_.Mode) $($_.Hash)`t$($_.Path)" }) -join "`n"
    [IO.File]::WriteAllText($cacheFile, $cacheInfo + "`n", (New-Object System.Text.UTF8Encoding($false)))
    cmd /c "git -C `"$repoRoot`" update-index --add --index-info < `"$cacheFile`""
    if ($LASTEXITCODE -ne 0) { throw "git update-index failed" }
    $tree = (Invoke-Git write-tree).Trim()
}
finally {
    $env:GIT_INDEX_FILE = $previousIndex
    Remove-Item $index, $cacheFile -Force -ErrorAction SilentlyContinue
}

# The parent is the published tip, so the branch only ever moves forward. A remote that cannot be asked
# stops the run: taken for "no branch yet", it gave a commit without a parent, which the push then could
# not put on the branch. Windows PowerShell turns a native command's stderr into a terminating error
# under Stop, hence Continue around these calls.
$ErrorActionPreference = "Continue"
& git -C $repoRoot ls-remote --exit-code --heads $Remote "refs/heads/$branch" 2>$null | Out-Null
$branchQuery = $LASTEXITCODE
$parent = $null
if ($branchQuery -eq 0) {
    # --refmap= keeps the fetch from updating refs/remotes/<remote>/upm as well.
    & git -C $repoRoot fetch --quiet --no-tags --refmap= $Remote "+refs/heads/${branch}:refs/upm-remote-tip" 2>$null
    $fetched = $LASTEXITCODE
    if ($fetched -eq 0) {
        $parent = (& git -C $repoRoot rev-parse refs/upm-remote-tip).Trim()
        & git -C $repoRoot update-ref -d refs/upm-remote-tip
    }
}
$existingTag = & git -C $repoRoot ls-remote --tags $Remote "refs/tags/$tag" 2>$null
$tagQuery = $LASTEXITCODE
$ErrorActionPreference = "Stop"
if ($branchQuery -ne 0 -and $branchQuery -ne 2) { throw "Could not ask $Remote for its $branch branch (git ls-remote exit $branchQuery)." }
if ($branchQuery -eq 0 -and -not $parent) { throw "Could not fetch $branch from $Remote." }
if ($tagQuery -ne 0) { throw "Could not ask $Remote for its tags (git ls-remote exit $tagQuery)." }

if ($parent -and (Invoke-Git rev-parse "$parent^{tree}").Trim() -eq $tree) {
    $commit = $parent
}
else {
    $sourceCommit = (Invoke-Git rev-parse --short "$Source^{commit}").Trim()
    $parentArgs = if ($parent) { @("-p", $parent) } else { @() }
    $commit = (Invoke-Git commit-tree $tree @parentArgs -m "AkerMCP $Version for Unity Package Manager" -m "plugins/unity at $sourceCommit, with the editor DLLs.").Trim()
}

$files = @(Invoke-Git ls-tree -r --name-only $tree)
$lineage = if (-not $parent) { "first on $branch" } elseif ($commit -eq $parent) { "already the tip of $branch" } else { "after $($parent.Substring(0, 8))" }
Write-Host "UPM: package $($packageJson.name) $expected, $($files.Count) files ($(@($files | Where-Object { $_ -like '*.dll' }).Count) DLLs), commit $($commit.Substring(0, 8)) ($lineage)"
if ($List) { $files | ForEach-Object { Write-Host "  $_" } }

if (-not $Push) {
    Write-Host "UPM: not pushed (-Push publishes $branch and $tag on $Remote)."
    return
}

# Branch and tag go together or not at all (--atomic): a tag that landed alone made every later run
# believe the version was published, and the branch never got it.
if ($existingTag) {
    Write-Host "UPM: $tag is already on $Remote; $branch is left as it is."
    return
}
Invoke-Git push --quiet --atomic $Remote "${commit}:refs/heads/$branch" "${commit}:refs/tags/$tag" | Out-Null
Write-Host "UPM: pushed $branch and $tag to $Remote."
