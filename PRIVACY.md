# Privacy policy

Sonolocal is a desktop app. It transcribes and summarizes your recordings on
your own PC. It has no servers, no account, no telemetry and no advertising.

## What stays on your PC

- Your recordings, their transcripts, the speaker names and the summaries are
  files in the recordings folder you choose. The app's settings, the tools and
  the models it installs are in `%APPDATA%\sonolocal`. Nothing from these
  folders is sent anywhere.
- The app only opens the audio files you give it: files you pick, drop onto
  the app, or the files of an input folder you choose.
- The optional Hugging Face sign-in stores an access token in the app's
  settings file (`sonolocal.json`). The token is sent to huggingface.co only,
  to download the models whose license requires a Hugging Face account. Sign
  out in the settings (Hugging Face) to remove it from the app.

## Network access

The app connects to the internet only to set itself up and to keep its tools
current:

- `api.github.com` and `github.com`: the releases of the tools it installs
  (whisper.cpp, llama.cpp, pyannote, ffmpeg and the build toolchain) and
  their update checks;
- `huggingface.co`: the model files you select and, if you sign in, the
  sign-in (a device code you confirm in your browser) and the user name of
  your Hugging Face account, which the settings page shows.

These requests carry the technical data of any download (your IP address and
the request headers). The app never sends your recordings, transcripts,
prompts or settings with them.

## Deletion

Delete a recording in the app (it is moved to the Recycle Bin) or delete its
folder yourself. Delete `%APPDATA%\sonolocal` to remove the settings, the
tools and the models. Nothing is stored anywhere else, so there is nothing
for the developer to access, correct or delete on request.

## Changes

This policy is versioned with the app in the repository (`PRIVACY.md`). A
change to the app that affects it updates this page.

## Contact

Questions about this policy: <https://github.com/JohannesHolzhaeuer/sonolocal/issues>.
