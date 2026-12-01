# Changelog

What changes for people who use Temno, one section per release. Each version matches the installer
on [temno.io](https://temno.io) and the tag of the same name in this repository.

## 0.1.0.1

- **Signed Windows installer and automatic update checks.** Temno is now distributed as an
  Azure-signed MSIX installer showing **Temno** as the publisher, with no manual certificate setup.
  Installed copies check for updates automatically and, when you choose **Install update**, verify
  the signed package and replace Temno in place while keeping your projects, settings and sign-in.
- **Cloud captions on noisy real-world audio.** Cloud transcription now tolerates noisy and
  overlapping speech without failing alignment or speaker attribution on minor untimed spans, while
  preserving exact word timestamps and overlap counts.
- **Plain cloud transcription error messages.** Desktop clients fail fast on non-transient service
  configuration or balance errors instead of retrying upload slots, and every transcription error
  maps to a plain, user-facing message.

## 0.1.0.0

The first public release of Temno's source and portable `Temno-win-x64.zip` build.
