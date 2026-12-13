# Privacy

Device Widget for Android runs locally. It has no telemetry, account service,
advertising, analytics, crash uploads or cloud synchronization.

The desktop application uses ADB over USB or Wi-Fi. The optional companion
uses a local encrypted WebSocket connection, normally forwarded over ADB.
Notification access requires a separate action on the phone. The companion
does not request contacts, call logs, phone state or SMS permissions.
Starting with companion 0.1.15, links opened by ordinary apps require confirmation
on the phone. The ADB shell can pair directly via a protected activity alias
for the loopback tunnel. The alias checks the caller's permission and does not
grant the companion any additional privileges.

## What stays on the computer

- The application stores preferences, window positions, device keys, the last
  device name and up to ten successful wireless connections in
  `AndroidWidget/desktop-settings.json` under the user's local application data.
  Connection entries may contain an address, port, ADB identifier, device name
  and mDNS service name. The widget can look up known services for automatic
  reconnection. Disable this under Connections in Settings or forget an entry.
  Forgetting an entry does not revoke the computer's authorization on Android.
- The widget keeps up to 200 unread operation events in
  `AndroidWidget/widget-notification-history.json`. These can include filenames,
  device labels, operation IDs and error messages with paths. Read, remove or
  clear events from the widget. Phone notifications are displayed transiently
  and are excluded from this history.
- The desktop certificate, private key, installation tokens and device links
  are stored in `AndroidWidget/companion-v1`. Do not share that directory or an
  active pairing link. The companion protects its saved token with Android Keystore.
- Screenshots, recordings and imported photos remain in the selected folders.
  Opening a supported phone file creates a temporary local copy in
  `DeviceWidget/Previews` under the system temporary directory. The widget
  trims this cache on startup and after opening a copy. The Diagnostics page
  in Settings also offers manual cleanup. Open files may remain until a later cleanup.
- Process diagnostics are collected on request and displayed on the Diagnostics
  page. The comparison is discarded when Settings closes. Review any
  diagnostic logs before sharing, as operating system errors may include paths.
- The widget checks the installed companion version locally over ADB when a
  phone connects. Installation and updates use the APK bundled with the desktop
  app and require an explicit click. The extracted APK is cached in
  `DeviceWidget/companion` under local application data. No update server
  receives device information.
- Copying an event, screenshot, photo or pairing link places it on the system clipboard.
  Clipboard history and synchronization follow your operating system settings.
