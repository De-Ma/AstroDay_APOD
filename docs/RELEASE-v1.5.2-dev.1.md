# AstroDay v1.5.2-dev.1

This is a development prerelease, not a stable release.

## Changes

- Automatic desktop changes keep the current wallpaper for at least 42 hours by default; the interval is adjustable in Settings.
- Enabling Favorites only immediately applies a random favorite to the configured desktop and optional lock-screen rotation targets. Manual changes restart the desktop interval.
- Enabled NASA sources download in parallel; the first successful result wins. This may use more bandwidth and select a different image resolution.
- The Library virtualizes its cards and retains reduced-resolution thumbnails while the window is open. Thumbnails are released when the window is hidden to the tray.
- Background UI work and preview decoding have been reduced, and the version label clearly identifies prerelease builds.

## Known limitations

- Large images can cause high memory use while browsing. Windows graphics allocations may remain after hiding the window.
- Lock-screen behavior depends on Windows configuration and requires further testing.
- The installer is unsigned and may trigger Windows warnings.
- The in-app update check follows stable releases, not newer prereleases.
