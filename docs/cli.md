# SafeNet command line

With SafeNet running, invoke the bundled wrapper or run the app binary directly.

```sh
/Applications/SafeNet.app/Contents/Resources/safenet status
/Applications/SafeNet.app/Contents/MacOS/SafeNetApp version
```

For a shorter command, add `alias safenet=/Applications/SafeNet.app/Contents/Resources/safenet` to your shell configuration.

| Command | Behavior |
| --- | --- |
| `status` | Show protection status, current IP and frozen apps. |
| `allow [IP\|subnet\|country]` | Allow the current IP or the supplied entry. |
| `pause [90s\|15m\|2h\|restart]` | Pause protection for a duration or until SafeNet restarts. |
| `resume` | Re-enable protection. |
| `close` | Close frozen apps immediately. |
| `panel` | Open the app panel. |
| `config` / `version` | Print the config path or version. |
