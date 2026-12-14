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

## Sharing between paired devices

Sharing is optional and available with both apps at version 0.1.16 or later.
A paired Android app can receive text and links while the screen is locked.
The app encrypts a separate inbox with an Android Keystore key. It can hold
up to ten items. Each item includes the sending computer label, a short
certificate fingerprint, the message and the time it arrived. The inbox
shows messages from the last hour. Expired records are removed on the next
read or write. You can delete an item earlier. The notification hides the body.
Reading or copying a message and opening an HTTP or HTTPS link require
an unlocked phone and a user action. The companion identifies links locally.
It opens the selected address only when you tap it.

The Android share sheet and system file picker give the companion temporary
read access to selected files. Confirm the computer and the payload on Android before sending.
The desktop receives the offer, including filenames and sizes or the text,
over the paired encrypted connection. File contents are read only after you
confirm the save on the computer. The default destination is the system
Downloads folder. Existing files are preserved. Finished
files stay in that folder even if you cancel a later file in the same transfer.
A text offer only writes to the desktop clipboard if you choose to copy it.
The widget neither logs shared text in the event history nor monitors the clipboard.
The optional clipboard shortcut reads text into a draft for review.
Direct ADB input is a separate action. It sends text as a command argument,
which may be visible to local process monitoring tools.

## What stays on the computer

- The application stores preferences, window positions, device keys, the last
  device name and up to ten successful wireless connections in
  `AndroidWidget/desktop-settings.json` under the user's local application data.
  Connection entries may contain an address, port, ADB identifier, device name
  and mDNS service name. The widget can look up known services for automatic
  reconnection. Disable this under Connections in Settings or forget an entry.
  Forgetting an entry does not revoke the computer's authorization on Android.
  After a file is saved, the widget remembers any custom destination you chose
  for incoming files. This setting applies to all phones on this computer.
  The same preferences file stores favorite folder paths per device, action
  visibility and order, battery thresholds and optional shortcut assignments.
  When enabled, global shortcuts are registered with the operating system.
  On Linux the desktop portal receives the command labels and proposed shortcuts.
- The widget keeps up to 200 unread operation events in
  `AndroidWidget/widget-notification-history.json`. These can include filenames,
  device labels, operation IDs and error messages with paths. Read, remove or
  clear events from the widget. Phone notifications are displayed transiently
  and are excluded from this history.
- The desktop certificate, private key, installation tokens and device links
  are stored in `AndroidWidget/companion-v1`. Do not share that directory or an
  active pairing link. The companion protects its saved token with Android Keystore.
- Screenshots, recordings and imported photos remain in the selected folders.
  Optional screenshot import looks for new files in the phone's Pictures/Screenshots
  and DCIM/Screenshots folders. It can continue while the phone is locked if ADB
  retains access. When popups are enabled, a preview appears beside the widget.
  Deleting the event leaves the saved file intact.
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
