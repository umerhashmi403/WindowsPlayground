# Threat model

What every project in this repo assumes. CTEnforcer, EdgeGuard and Classifier Gate were audited against it.

These are self-binding tools: the owner of a PC installs them as an administrator so that his own standard accounts (`UserA` and `UserB` in the examples) can't undo them later.

- **The adversary is a standard account** with no administrator password. It can run its own programs and scripts at normal (Medium) integrity in its own session, open any file or pipe that standard accounts may open, and change its own per-user settings. Closing script execution entirely is separate work, so the audits assume it is possible.
- **The setup is in place:**
  - the install folders are writable by administrators only;
  - standard accounts can't change the time zone or the clock;
  - AppLocker runs programs only from Program Files and the Windows folder;
  - the prerequisites in the [CTEnforcer install guide](../CTEnforcer/docs/install.md#prerequisites-once-per-computer-as-administrator) are met.
- **Out of scope:** anything that needs administrator rights, and physical or boot-time attacks. BitLocker and a firmware password cover those separately. Secure Boot adds to them only without EdgeGuard, whose test-signed driver [needs it off](../EdgeGuard/README.md#secure-boot).

Classifier Gate adds [a few assumptions of its own](../ClaudeGate/docs/audits/README.md#threat-model) about Edge.

## How weaknesses are written up

By property: what could go wrong, and how it was handled. Documents, comments and commit messages leave out the steps, for fixed problems too, because these tools bind their own author.

Open weaknesses are listed the same way, next to the limits that follow from the design, because anyone who installs a tool needs to know both.
