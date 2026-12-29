# =========================================================================
# update-check.ps1 - "is there a newer UO Offline?" check, run at launch.
#
# start.ps1 calls this before it starts anything. The rules it follows:
#
#   - No internet, GitHub down, rate-limited, anything at all goes wrong:
#     say nothing and let the game start. A failed check must never cost
#     the player their session.
#   - Already up to date: say nothing. No popup, no splash, no "you are on
#     the latest version" box.
#   - Behind: show one dialog listing what the update actually contains,
#     and let the player choose. Declining is remembered per version, so
#     the same update never nags twice.
#
# It writes exactly one line to stdout, which start.ps1 reads:
#   continue  - carry on and launch the game
#   updating  - the installer was started; do not launch the game
#
# Anything else this prints goes to stderr or nowhere, so start.ps1's
# parse stays simple.
# =========================================================================

$ErrorActionPreference = "Stop"

$InstallRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$StampPath   = Join-Path $InstallRoot "uo-offline-version.json"
$SkipPath    = Join-Path $InstallRoot "uo-offline-skipped.txt"

# How long we are willing to make the player wait on the network before
# giving up and just starting the game.
$TimeoutSec = 6

function Emit([string]$verdict) {
    Write-Output $verdict
}

# -------------------------------------------------------------------------
# Everything below is best-effort. One try/catch around the whole check
# means any unexpected failure lands on "continue" instead of a stack
# trace in the player's face.
# -------------------------------------------------------------------------
try {
    # A development install, where the bots are being worked on. An update
    # would copy the released code and data over the unreleased work, so
    # never offer one. Create dev-install.txt next to this script to opt out.
    if (Test-Path (Join-Path $InstallRoot "dev-install.txt")) {
        Emit "continue"
        return
    }

    if (-not (Test-Path $StampPath)) {
        # No version stamp: installed before this feature existed, or the
        # stamp could not be written. Nothing to compare against.
        Emit "continue"
        return
    }

    $stamp = Get-Content $StampPath -Raw | ConvertFrom-Json
    $localSha = $stamp.Sha
    $repo     = $stamp.Repo
    $branch   = $stamp.Branch

    if ([string]::IsNullOrWhiteSpace($localSha) -or
        [string]::IsNullOrWhiteSpace($repo) -or
        [string]::IsNullOrWhiteSpace($branch)) {
        Emit "continue"
        return
    }

    # PowerShell 5.1 still defaults to TLS 1.0 on some boxes; GitHub needs 1.2.
    try {
        [Net.ServicePointManager]::SecurityProtocol =
            [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    } catch { }

    $headers = @{ "User-Agent" = "uo-offline-launcher" }

    $head = Invoke-RestMethod -Uri "https://api.github.com/repos/$repo/commits/$branch" `
        -Headers $headers -TimeoutSec $TimeoutSec
    $remoteSha = $head.sha

    if ([string]::IsNullOrWhiteSpace($remoteSha) -or $remoteSha -eq $localSha) {
        # Up to date. Say nothing at all.
        Emit "continue"
        return
    }

    # The player already said "skip" to exactly this version.
    if (Test-Path $SkipPath) {
        $skipped = (Get-Content $SkipPath -Raw).Trim()
        if ($skipped -eq $remoteSha) {
            Emit "continue"
            return
        }
    }

    # What does the update actually contain? UPDATE-NOTES.txt on the
    # branch, written by hand.
    #
    # This used to be assembled from commit messages through the compare
    # API: subject on the bullet, body indented underneath, trailers
    # stripped. It worked, and it read like a developer talking to another
    # developer, because that is what commit messages are. Someone opening
    # the launcher wants to know what is different in the GAME. So the
    # notes are a file in the repo now and this just shows it.
    #
    # Same failure rule as the rest of this script: if the file cannot be
    # fetched, say something generic rather than dropping the check.
    $lines = @()
    try {
        $notes = Invoke-RestMethod `
            -Uri "https://raw.githubusercontent.com/$repo/$branch/UPDATE-NOTES.txt" `
            -Headers $headers -TimeoutSec $TimeoutSec
        if ($notes -is [array]) { $notes = $notes -join "`n" }
        $notes = ([string]$notes) -replace "`r`n", "`n"
        if ($notes.Trim()) {
            $lines = @(($notes.TrimEnd() -split "`n") -join "`r`n")
        }
    } catch {
        $lines = @()
    }

    if ($lines.Count -eq 0) {
        $lines = @("A new version is available on GitHub.")
    }

    # The notes speak for themselves. No generated heading on top of them.
    # The installer line stays: it is the one thing somebody needs to know
    # before clicking Update, and it is not news.
    $body = ($lines -join "`r`n") +
        "`r`n`r`nUpdating re-runs the installer, which rebuilds the server with " +
        "the new bots. Your world, characters and accounts are kept."

    # ---------------------------------------------------------------------
    # The dialog. WinForms rather than a console prompt because the desktop
    # shortcut runs the launcher minimized - a Read-Host would be invisible
    # and the player would just see the game never start.
    # ---------------------------------------------------------------------
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing

    $form = New-Object System.Windows.Forms.Form
    $form.Text = "UO Offline - update available"
    $form.Size = New-Object System.Drawing.Size(560, 420)
    $form.StartPosition = "CenterScreen"
    $form.FormBorderStyle = "FixedDialog"
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    # The launcher is minimized, so without this the dialog can open behind
    # everything and look like a hang.
    $form.TopMost = $true

    # A RichTextBox so a line in the notes can be bold. A line written as
    # **like this** shows in bold without the asterisks.
    $text = New-Object System.Windows.Forms.RichTextBox
    $text.ReadOnly = $true
    $text.ScrollBars = "Vertical"
    $text.Location = New-Object System.Drawing.Point(14, 14)
    $text.Size = New-Object System.Drawing.Size(520, 300)
    $text.BackColor = [System.Drawing.Color]::White
    $form.Controls.Add($text)
    $boldFont = New-Object System.Drawing.Font($text.Font, [System.Drawing.FontStyle]::Bold)
    # Strip the markers and remember where each bold line starts. The
    # positions are counted from the text itself: the control's own line
    # numbers count wrapped screen lines, which lands on the wrong line.
    $boldSpans = @()
    $plainLines = @()
    $pos = 0
    foreach ($line in ($body -split "`r`n")) {
        if ($line -match '^\s*\*\*(.+)\*\*\s*$') {
            $line = $Matches[1]
            $boldSpans += ,@($pos, $line.Length)
        }
        $plainLines += $line
        $pos += $line.Length + 1
    }
    $text.Text = $plainLines -join "`n"
    foreach ($span in $boldSpans) {
        $text.Select($span[0], $span[1])
        $text.SelectionFont = $boldFont
    }
    $text.SelectionStart = 0

    $btnUpdate = New-Object System.Windows.Forms.Button
    $btnUpdate.Text = "Update Now"
    $btnUpdate.Location = New-Object System.Drawing.Point(14, 328)
    $btnUpdate.Size = New-Object System.Drawing.Size(120, 30)
    $btnUpdate.DialogResult = [System.Windows.Forms.DialogResult]::Yes
    $form.Controls.Add($btnUpdate)

    $btnLater = New-Object System.Windows.Forms.Button
    $btnLater.Text = "Play Now"
    $btnLater.Location = New-Object System.Drawing.Point(144, 328)
    $btnLater.Size = New-Object System.Drawing.Size(120, 30)
    $btnLater.DialogResult = [System.Windows.Forms.DialogResult]::No
    $form.Controls.Add($btnLater)

    $btnSkip = New-Object System.Windows.Forms.Button
    $btnSkip.Text = "Skip This Version"
    $btnSkip.Location = New-Object System.Drawing.Point(274, 328)
    $btnSkip.Size = New-Object System.Drawing.Size(140, 30)
    $btnSkip.DialogResult = [System.Windows.Forms.DialogResult]::Ignore
    $form.Controls.Add($btnSkip)

    $form.AcceptButton = $btnUpdate
    $form.CancelButton = $btnLater

    $answer = $form.ShowDialog()
    $form.Dispose()

    if ($answer -eq [System.Windows.Forms.DialogResult]::Ignore) {
        Set-Content -Path $SkipPath -Value $remoteSha -Encoding ASCII
        Emit "continue"
        return
    }

    if ($answer -ne [System.Windows.Forms.DialogResult]::Yes) {
        Emit "continue"
        return
    }

    # ---------------------------------------------------------------------
    # Update: fetch the branch zip and hand off to its installer. The
    # installer is the thing that knows how to deploy and rebuild, and it
    # is safe to re-run, so there is no separate update path to maintain.
    # ---------------------------------------------------------------------
    $work = Join-Path $env:TEMP ("uo-offline-update-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    $zip = Join-Path $work "source.zip"

    Invoke-WebRequest -Uri "https://github.com/$repo/archive/$branch.zip" `
        -OutFile $zip -Headers $headers

    Expand-Archive -Path $zip -DestinationPath $work -Force

    $installer = Get-ChildItem -Path $work -Recurse -Filter "install.ps1" |
        Select-Object -First 1

    if ($null -eq $installer) {
        [System.Windows.Forms.MessageBox]::Show(
            "The update downloaded but install.ps1 was not in it. Starting the game normally.",
            "UO Offline") | Out-Null
        Emit "continue"
        return
    }

    # Visible window on purpose: the rebuild takes minutes and a silent
    # background job would look like the launcher did nothing.
    #
    # -InstallPath is the folder this script lives in, which is the install
    # being updated. Without it the installer falls back to its default,
    # %USERPROFILE%\uo-modernuo. Anyone who picked a different folder got
    # a second, empty install there: no accounts, a new owner prompt, and
    # the desktop shortcut repointed at it.
    Start-Process -FilePath "powershell.exe" -ArgumentList @(
        "-NoProfile", "-ExecutionPolicy", "Bypass",
        "-File", "`"$($installer.FullName)`"",
        "-InstallPath", "`"$InstallRoot`""
    ) -WorkingDirectory $installer.DirectoryName | Out-Null

    # Stay open until the installer's window is up. Windows Terminal puts it
    # in the same Terminal as this launcher, and if the launcher finishes at
    # the wrong moment Terminal closes and takes the installer with it: the
    # player clicked Update Now and nothing happened.
    Start-Sleep -Seconds 5

    Emit "updating"
    return
}
catch {
    # Offline, DNS failure, GitHub down, rate limited, malformed json,
    # anything: the player just gets their game.
    Emit "continue"
}
