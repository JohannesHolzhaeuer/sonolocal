# Changelog

## [0.15.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.14.0...v0.15.0) (2026-11-28)


### Features

* add optional audio preprocessing before transcribing ([#70](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/70)) ([db86d7a](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/db86d7a91ed47af09939dc52a1aaf642d9060039))
* add optional spelling correction before summarizing ([#71](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/71)) ([bd20c87](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/bd20c87081dfa8cb9b365dd7649ee068bb2dbd06))
* add per-recording settings profiles ([#69](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/69)) ([6da98ac](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/6da98ac29802f021c92fa352549e4d54d4e05c70))
* support Intel systems (SYCL for llama, per-tool backends) ([#67](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/67)) ([f4c02b7](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f4c02b756e3b65690dd2b5297b3d76af95144454))

## [0.14.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.13.2...v0.14.0) (2026-11-28)


### Features

* drag and drop audio files onto the local source page ([#64](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/64)) ([8251ebd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/8251ebda897938a158db99cafaf27ed3ab2cf6f9))
* icon header buttons and a usable minimum window size ([#63](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/63)) ([3647c32](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/3647c3221365ec7bfc86457610e3e2c74a4f320b))
* let the user name the speakers of an attributed recording ([#65](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/65)) ([1b07d60](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/1b07d60784d50fd53e604061da729e2526403fdb))


### Bug Fixes

* use the app icon for the unpackaged executable ([#62](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/62)) ([3b836cf](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/3b836cf77724ebaee1ce98a6dfe1dcf1768a93d6))

## [0.13.2](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.13.1...v0.13.2) (2026-11-28)


### Bug Fixes

* read the RTTM speaker id from the right column ([#60](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/60)) ([542e0a4](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/542e0a44ad2865ff9b39b5de288f037eab6bb5f6))

## [0.13.1](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.13.0...v0.13.1) (2026-11-28)


### Bug Fixes

* decode the diarization audio with soundfile instead of torchcodec ([#58](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/58)) ([72fa65f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/72fa65f2e904a4505e3c6d108c10d864c5faa334))

## [0.13.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.12.0...v0.13.0) (2026-11-27)


### Features

* per-recording language and VAD settings ([#56](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/56)) ([88ab9f2](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/88ab9f22c5b94b1547c8bbe53c2284f203ec50f5))

## [0.12.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.11.1...v0.12.0) (2026-11-27)


### Features

* let the user pick the recording language ([#53](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/53)) ([0e2f71f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/0e2f71fd28234a96cb4784b9536cec6e7134ffca))


### Bug Fixes

* collapse repetition loops in the TSV derivation ([#55](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/55)) ([583aa5b](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/583aa5b84338a70173a27256b97b68a3824239da))

## [0.11.1](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.11.0...v0.11.1) (2026-11-27)


### Bug Fixes

* derive the per-line timing from whisper's JSON output ([#51](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/51)) ([d7f7dad](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d7f7dad9ff2c392f7120035de9a3d9463099b33b))

## [0.11.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.10.2...v0.11.0) (2026-11-27)


### Features

* attribute speakers in transcripts (pyannote, opt-in) ([#49](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/49)) ([4578ce3](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4578ce3f80112a3abf93d02cc7c2c20c07a8d1eb))

## [0.10.2](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.10.1...v0.10.2) (2026-11-27)


### Bug Fixes

* collapse whisper repetition loops in transcripts ([#47](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/47)) ([06825bb](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/06825bbfac759093025bea07118902eeb6cbb316))
* don't crash when picking a recording source ([#46](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/46)) ([2c8a0ce](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/2c8a0ce15d8dc3ea985eb52e5590926d2353dceb))

## [0.10.1](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.10.0...v0.10.1) (2026-11-27)


### Bug Fixes

* quantize the llama KV cache so 32k-context runs fit in GPU memory ([#44](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/44)) ([f442641](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f44264122847ab2d72935e5baed7c2b53736e3a9))
* read the tool output as UTF-8 so the log is not mangled ([#45](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/45)) ([70fc819](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/70fc819ba96f8f89e57baafd7dec35d693555bfe))
* summarize long transcripts and stream tool output into a copyable log ([#41](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/41)) ([594d60e](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/594d60eef2d5bd95854b6063cc861ce654e977ea))


### Miscellaneous Chores

* replace the app icons with a live-transcribe glyph ([#42](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/42)) ([cc0b51f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/cc0b51f8357c9fec5720ce0ac0ad43d3da1e146a))

## [0.10.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.9.0...v0.10.0) (2026-11-27)


### Features

* wizard-like workbench with per-source pages ([7a9d151](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/7a9d1516ec7607d7590c581e94e6e2ca93a78790))

## [0.9.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.8.2...v0.9.0) (2026-11-26)


### Features

* progress bar for transcriptions and other long-running steps ([#38](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/38)) ([d219717](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d21971742a3778419463667cda4879d2cd03f2ca))
* whisper initial-prompt hints and full pipeline for imported files ([#35](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/35)) ([5727a79](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/5727a79fcdc69068675c248a87200c3441ac172a))


### Bug Fixes

* re-provision tools when the selected backend no longer matches ([#37](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/37)) ([60a57d0](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/60a57d0f3c309089494027488382f5909e5f22f1))

## [0.8.2](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.8.1...v0.8.2) (2026-11-26)


### Bug Fixes

* gate the Linux-only bluer dependency when building plaude on Windows ([#33](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/33)) ([589d7ee](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/589d7eea65790b6c29b9ad63e9babde8b870b3c1))

## [0.8.1](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.8.0...v0.8.1) (2026-11-26)


### Bug Fixes

* bundle the Windows App Runtime into the unpackaged dev build ([#31](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/31)) ([fca7240](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/fca7240650e28977a41a1ec6a043fed30c778620))

## [0.8.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.7.0...v0.8.0) (2026-11-25)


### Features

* fit-based model recommendation + pick models in the wizard ([#29](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/29)) ([2540d8c](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/2540d8c71e38d51f80e7ec38d0efb63d0fdbcf35))


### Bug Fixes

* ship the .NET runtime with the folder release zip ([#28](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/28)) ([cec94d9](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/cec94d92b5f53cebf0c54529b14b65d0bb1b424b))

## [0.7.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.6.0...v0.7.0) (2026-11-25)


### Features

* recordings from local files and the Plaud cloud ([#26](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/26)) ([0e090e1](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/0e090e18a29f7798482288b6ba35bc1c257207a2))

## [0.6.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.5.0...v0.6.0) (2026-11-25)


### Features

* download, transcribe and summarize Plaud Note recordings locally ([#24](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/24)) ([603fed8](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/603fed885b1529933bc6a197ee78152c72c2f2b7))

## [0.5.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.4.0...v0.5.0) (2026-11-24)


### Features

* self-provision the build toolchain for source builds ([#23](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/23)) ([fa3b5e8](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/fa3b5e87cd368827b2507a3cdd52416e4d18468d))


### Bug Fixes

* surface tool setup errors in the wizard log and clean up read-only leftovers ([#21](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/21)) ([be3af55](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/be3af55e57b4c1abfcf0d1de586d5760d52c4f10))

## [0.4.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.3.1...v0.4.0) (2026-11-24)


### Features

* ship a single-file executable as a second release artifact ([#19](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/19)) ([dcf78da](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/dcf78daf7655e286a27765b23762f77e13268a5f))

## [0.3.1](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.3.0...v0.3.1) (2026-11-24)


### CI / Build

* add a manual caller workflow for release-artifact ([#16](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/16)) ([109886d](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/109886de4851f81ead1c551fabe4c29840d74755))
* attach a self-contained exe zip to releases instead of the MSIX ([#14](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/14)) ([4d95934](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4d959349179a917c585fff8c6ee0d3f006c3e37b))
* create releases from existing tags without target_commitish ([#17](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/17)) ([90e7ff9](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/90e7ff9bd4646bfbc899428b2260340807eaf9e1))

## [0.3.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.2.0...v0.3.0) (2026-11-24)


### ⚠ BREAKING CHANGES

* replace the Python CLI with a WinUI 3 app and setup wizard ([#10](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/10))

### Features

* plaud download subcommand pulls selected recordings ([#9](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/9)) ([005e82f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/005e82f3b689f86e456f9fc7138dc0f4f7d0c9d9))
* plaud subcommand lists Plaud Note recordings via the plaude CLI ([#7](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/7)) ([d21bc59](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d21bc5922846ceff47f52adafa218b014ac0501d))
* replace the Python CLI with a WinUI 3 app and setup wizard ([#10](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/10)) ([bb145e6](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/bb145e6723a780390d929b42e87ef06fc57edb49))


### Bug Fixes

* normalize three-part appxmanifest versions in the MSIX build ([#13](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/13)) ([41446c9](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/41446c98461b6dd813cc1f117aa0211efe6ca703))


### CI / Build

* let release-please read its config file instead of bypassing it ([#12](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/12)) ([f869029](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f869029463e44d33c9b680dd42ed3f9828ca7dde))

## [0.2.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.1.0...v0.2.0) (2026-11-23)


### Features

* doctor subcommand checks and provisions the local toolchain ([#5](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/5)) ([51ba312](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/51ba3129afd95215ae81c97c267940c80facf5ed))
