# Changelog

## [0.17.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.16.0...v0.17.0) (2026-12-13)


### ⚠ BREAKING CHANGES

* replace the Python CLI with a WinUI 3 app and setup wizard ([#10](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/10))

### Features

* add a default input directory for local file input ([#92](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/92)) ([9350003](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/935000353ff0687609b64aeaa92239b6f98ee6f8))
* add fluent icons to app UI ([#108](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/108)) ([de42946](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/de42946ef0b632ff7a2f62c01695ec9257fe7064))
* add model download details and custom storage ([#93](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/93)) ([1557b09](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/1557b09ee3681ebbe090799ea95add372631a056))
* add optional audio preprocessing before transcribing ([#70](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/70)) ([db86d7a](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/db86d7a91ed47af09939dc52a1aaf642d9060039))
* add optional spelling correction before summarizing ([#71](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/71)) ([bd20c87](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/bd20c87081dfa8cb9b365dd7649ee068bb2dbd06))
* add per-recording settings profiles ([#69](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/69)) ([6da98ac](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/6da98ac29802f021c92fa352549e4d54d4e05c70))
* add Qwen4/API inference and MSI-only distribution ([#113](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/113)) ([0d1e426](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/0d1e4269ab2c51e3cab6026fb40c15aeddb63a4a))
* always store local imports as FLAC ([#103](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/103)) ([f8a1e1d](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f8a1e1d95b1b9318f2808949d4dd450c68720533))
* attribute speakers in transcripts (pyannote, opt-in) ([#49](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/49)) ([4578ce3](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4578ce3f80112a3abf93d02cc7c2c20c07a8d1eb))
* cancel a running transcription job ([#85](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/85)) ([b7e8a56](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b7e8a56280a9944a51e0240be5dbcb6bf270305a))
* complete MSIX Store assets and metadata ([#100](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/100)) ([b9dc2dc](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b9dc2dc0c2bccd09d0330c27721a69937438e45b))
* distribute framework-dependent MSIX ([#98](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/98)) ([d71f969](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d71f969b7d3c14918e7b012b3543d0aab9c0fb31))
* doctor subcommand checks and provisions the local toolchain ([#5](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/5)) ([51ba312](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/51ba3129afd95215ae81c97c267940c80facf5ed))
* download, transcribe and summarize Plaud Note recordings locally ([#24](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/24)) ([603fed8](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/603fed885b1529933bc6a197ee78152c72c2f2b7))
* drag and drop audio files onto the local source page ([#64](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/64)) ([8251ebd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/8251ebda897938a158db99cafaf27ed3ab2cf6f9))
* fit-based model recommendation + pick models in the wizard ([#29](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/29)) ([2540d8c](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/2540d8c71e38d51f80e7ec38d0efb63d0fdbcf35))
* icon header buttons and a usable minimum window size ([#63](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/63)) ([3647c32](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/3647c3221365ec7bfc86457610e3e2c74a4f320b))
* let the user name the speakers of an attributed recording ([#65](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/65)) ([1b07d60](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/1b07d60784d50fd53e604061da729e2526403fdb))
* let the user pick the recording language ([#53](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/53)) ([0e2f71f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/0e2f71fd28234a96cb4784b9536cec6e7134ffca))
* live processing output, resumable runs and per-step progress ([#116](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/116)) ([af626a7](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/af626a74df46e7b74bc3b9f3965da6cca1253dae))
* name speakers before summarization ([#94](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/94)) ([14af983](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/14af983f8293cd406c5367a347497254a842f8e1))
* offer the profile's speaker names as suggestions in the naming dialog ([#74](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/74)) ([e467240](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/e467240edf18069e7223a8deb5a885cc38c5fbd0))
* offer tool updates at startup ([#115](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/115)) ([4205b76](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4205b769ad8df355f9790790c7795ef5146614d0))
* open the window maximized and stretch the pages to the full width ([#81](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/81)) ([b3b4762](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b3b47622381c944dbc3e4bd8424332333c38270e))
* per-recording language and VAD settings ([#56](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/56)) ([88ab9f2](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/88ab9f22c5b94b1547c8bbe53c2284f203ec50f5))
* plaud download subcommand pulls selected recordings ([#9](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/9)) ([005e82f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/005e82f3b689f86e456f9fc7138dc0f4f7d0c9d9))
* plaud subcommand lists Plaud Note recordings via the plaude CLI ([#7](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/7)) ([d21bc59](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d21bc5922846ceff47f52adafa218b014ac0501d))
* polish the transcription workbench ([#109](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/109)) ([f5b7085](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f5b70857de4d55556a8a4466d2ad4db779560e1f))
* progress bar for transcriptions and other long-running steps ([#38](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/38)) ([d219717](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d21971742a3778419463667cda4879d2cd03f2ca))
* recordings from local files and the Plaud cloud ([#26](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/26)) ([0e090e1](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/0e090e18a29f7798482288b6ba35bc1c257207a2))
* remember the workbench's input source to skip the source step ([#78](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/78)) ([b2438fa](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b2438fac00cb2f83e445a1fdc42dc7d64df37969))
* replace the Python CLI with a WinUI 3 app and setup wizard ([#10](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/10)) ([bb145e6](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/bb145e6723a780390d929b42e87ef06fc57edb49))
* restructure the workbench around profiles ([#72](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/72)) ([4fed09d](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4fed09da584a7f6d3d5682d45db1411e1907943c))
* resumable downloads with progress ([#84](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/84)) ([26254cc](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/26254cc90cd539597439fc7d88b9f0e90a18b2bd))
* self-provision the build toolchain for source builds ([#23](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/23)) ([fa3b5e8](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/fa3b5e87cd368827b2507a3cdd52416e4d18468d))
* ship a single-file executable as a second release artifact ([#19](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/19)) ([dcf78da](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/dcf78daf7655e286a27765b23762f77e13268a5f))
* show the profiles and environment settings as pages, not dialogs ([#76](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/76)) ([edf9bfc](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/edf9bfcfa4e66decf876eed16c25160a695a6e08))
* support Intel systems (SYCL for llama, per-tool backends) ([#67](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/67)) ([f4c02b7](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f4c02b756e3b65690dd2b5297b3d76af95144454))
* use checkbox for profile audio enhancement ([#104](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/104)) ([e18e545](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/e18e545bfc5e5094d61df0f0514df69ce3f0bb29))
* use On/Off toggle for audio enhancement ([#106](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/106)) ([6ef80e6](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/6ef80e65be789d5bea0e63020401760f1bd568d8))
* whisper initial-prompt hints and full pipeline for imported files ([#35](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/35)) ([5727a79](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/5727a79fcdc69068675c248a87200c3441ac172a))
* wizard-like workbench with per-source pages ([7a9d151](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/7a9d1516ec7607d7590c581e94e6e2ca93a78790))


### Bug Fixes

* bundle the Windows App Runtime into the unpackaged dev build ([#31](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/31)) ([fca7240](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/fca7240650e28977a41a1ec6a043fed30c778620))
* collapse repetition loops in the TSV derivation ([#55](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/55)) ([583aa5b](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/583aa5b84338a70173a27256b97b68a3824239da))
* collapse whisper repetition loops in transcripts ([#47](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/47)) ([06825bb](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/06825bbfac759093025bea07118902eeb6cbb316))
* decode the diarization audio with soundfile instead of torchcodec ([#58](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/58)) ([72fa65f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/72fa65f2e904a4505e3c6d108c10d864c5faa334))
* derive the per-line timing from whisper's JSON output ([#51](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/51)) ([d7f7dad](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d7f7dad9ff2c392f7120035de9a3d9463099b33b))
* don't crash when picking a recording source ([#46](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/46)) ([2c8a0ce](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/2c8a0ce15d8dc3ea985eb52e5590926d2353dceb))
* enforce subprocess timeouts ([#82](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/82)) ([4374aad](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4374aadf9099799d7c53452d140c1520da69d4c9))
* gate the Linux-only bluer dependency when building plaude on Windows ([#33](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/33)) ([589d7ee](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/589d7eea65790b6c29b9ad63e9babde8b870b3c1))
* keep speaker name controls with their list ([#96](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/96)) ([97f2375](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/97f237531ebed8457b19a0c8efb5852122290cbd))
* make audio enhancement explicitly on or off ([#97](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/97)) ([63ff27b](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/63ff27be9a6b818dd02ac960d93544bab3c75783))
* make development builds self-contained ([#102](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/102)) ([240b66e](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/240b66e66d63aea3fc87b48a628ee670bc2e5186))
* make the settings page overlay opaque ([#77](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/77)) ([cd4ff52](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/cd4ff521f92195a5c4408f803dab8c1a695ebe5c))
* normalize three-part appxmanifest versions in the MSIX build ([#13](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/13)) ([41446c9](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/41446c98461b6dd813cc1f117aa0211efe6ca703))
* place the speaker-name add/remove controls next to the list ([#91](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/91)) ([d310270](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d310270e5b53dce7c236a5da003a033200a40aa6)), closes [#80](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/80)
* quantize the llama KV cache so 32k-context runs fit in GPU memory ([#44](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/44)) ([f442641](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f44264122847ab2d72935e5baed7c2b53736e3a9))
* re-provision tools when the selected backend no longer matches ([#37](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/37)) ([60a57d0](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/60a57d0f3c309089494027488382f5909e5f22f1))
* read the RTTM speaker id from the right column ([#60](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/60)) ([542e0a4](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/542e0a44ad2865ff9b39b5de288f037eab6bb5f6))
* read the tool output as UTF-8 so the log is not mangled ([#45](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/45)) ([70fc819](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/70fc819ba96f8f89e57baafd7dec35d693555bfe))
* rename profile management buttons ([#105](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/105)) ([d5212e1](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d5212e171fd65bcb12de6b1144d764a5a76c5096))
* rename settings file to transcribe.json ([#107](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/107)) ([5d392cd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/5d392cd677ae51f1331223fa924ca6baf7748c0b))
* repair MSI upgrades and llama release discovery ([#114](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/114)) ([f36ad1f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f36ad1f78575ea5653bdbf50fd64a774f86afd35))
* repair the release MSI build path ([#117](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/117)) ([03a2d6f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/03a2d6f5998a60987039f9112e58ea8333626af0))
* resolve solution build warnings ([#101](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/101)) ([2dfd6c4](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/2dfd6c4fc86e2d400823d479b3dc28dfb1c8c11f))
* ship the .NET runtime with the folder release zip ([#28](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/28)) ([cec94d9](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/cec94d92b5f53cebf0c54529b14b65d0bb1b424b))
* stop the settings dialogs cutting off their content ([#75](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/75)) ([f078acd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f078acd0894c08f333d354b7c973bdcd0619859c))
* stop the wizard from wiping the saved Hugging Face token ([#89](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/89)) ([c5d2624](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/c5d2624a1e72017658513c4b994988a868493abb))
* summarize long transcripts and stream tool output into a copyable log ([#41](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/41)) ([594d60e](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/594d60eef2d5bd95854b6063cc861ce654e977ea))
* surface tool setup errors in the wizard log and clean up read-only leftovers ([#21](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/21)) ([be3af55](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/be3af55e57b4c1abfcf0d1de586d5760d52c4f10))
* use the app icon for the unpackaged executable ([#62](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/62)) ([3b836cf](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/3b836cf77724ebaee1ce98a6dfe1dcf1768a93d6))
* verify download checksums ([#86](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/86)) ([01cab0f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/01cab0fe652e6975c0a9c939e3e8f19fd819c00f))


### Miscellaneous Chores

* bootstrap repository with CI, commitlint, release-please and docs ([839694c](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/839694cfb282019d7d1e4246c0a226e7f46d9623))
* **deps-dev:** bump @commitlint/cli from 21.2.4 to 21.3.0 ([#111](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/111)) ([6cddb30](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/6cddb30d6dc5d770772ee86a3ab77545bf588175))
* **deps-dev:** bump @commitlint/types from 21.2.3 to 21.3.0 ([#112](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/112)) ([b098fea](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b098feaebbaad2634ae4434dddad47d625f31e28))
* **deps-dev:** update pytest requirement from &gt;=8.0 to &gt;=9.2.0 ([#1](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/1)) ([fc1dccb](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/fc1dccb9f24321ee3aa01e17f15c510bc357b4d8))
* **deps-dev:** update pytest-cov requirement from &gt;=5.0 to &gt;=7.1.0 ([#2](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/2)) ([7af87a6](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/7af87a6e0b96f45610bebfaf1f6355a763bec9e4))
* **deps-dev:** update ruff requirement from &gt;=0.6 to &gt;=0.17.6 ([#3](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/3)) ([57ccdf7](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/57ccdf7dcabcd790ba6b34c66a5e07006187117a))
* **deps-dev:** update setuptools requirement from &gt;=68 to &gt;=84.2.1 ([#4](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/4)) ([9b4e442](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/9b4e442c4cef0ca36571a509f79284c646d1161b))
* **main:** release 0.10.0 ([749ab44](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/749ab44f27c2915861933e5aaecf2686947b5acd))
* **main:** release 0.10.1 ([#43](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/43)) ([963c3e3](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/963c3e3bac3df61485e2cfdb513ebc147effb4d6))
* **main:** release 0.10.2 ([#48](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/48)) ([6e6b447](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/6e6b447778fd40ee7c305db53d273da58c907e72))
* **main:** release 0.11.0 ([#50](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/50)) ([1f87348](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/1f87348773383f92b8228baf0f929b76623ddd8e))
* **main:** release 0.11.1 ([#52](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/52)) ([fab7bfd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/fab7bfdeb77daed3169fe13c2d92880e8409ffcd))
* **main:** release 0.12.0 ([#54](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/54)) ([c752360](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/c7523609a992808d50b8947dca938296deddcb11))
* **main:** release 0.13.0 ([#57](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/57)) ([8eeacec](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/8eeacecc05c442b875db7dbe6cfcb3fec0e2825a))
* **main:** release 0.13.1 ([#59](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/59)) ([585f828](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/585f828a0dbb1333bdc2db5d8352dc500bea41db))
* **main:** release 0.13.2 ([#61](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/61)) ([d3d3a4a](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d3d3a4a437a49f95fd21eab75136a817284e363f))
* **main:** release 0.14.0 ([#66](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/66)) ([31a7f00](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/31a7f006d65b8150a58d07f7bada25912356d233))
* **main:** release 0.15.0 ([#68](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/68)) ([fb9957f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/fb9957fea0702c3cc5759fa4c07cacc81fb9878c))
* **main:** release 0.16.0 ([#73](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/73)) ([7c7098c](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/7c7098c0f0329f0df98727091fa297da4154aabe))
* **main:** release 0.2.0 ([#6](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/6)) ([670d5f4](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/670d5f4466d592bb69d459a8fed6928441857a8a))
* **main:** release 0.3.0 ([#8](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/8)) ([61d22da](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/61d22dacee5d95cd5a8468893431a7c943f0619a))
* **main:** release 0.3.1 ([#15](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/15)) ([cbc3272](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/cbc32727f58aa522c4caba6f872942ba1988246f))
* **main:** release 0.4.0 ([#20](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/20)) ([ff0d51f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/ff0d51f1f4cf752a6c1680a22a5caa6dab2549e5))
* **main:** release 0.5.0 ([#22](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/22)) ([ba06074](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/ba06074d67ec48aa4dfc9c5bbf989771cc3ad2d2))
* **main:** release 0.6.0 ([#25](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/25)) ([5b4c1e9](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/5b4c1e9c254d6049ddec25999d5c5da611dce699))
* **main:** release 0.7.0 ([#27](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/27)) ([6e968ff](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/6e968ff07b760f00730380e60e4166aeb659291e))
* **main:** release 0.8.0 ([#30](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/30)) ([bce0a39](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/bce0a39d3cb70a536c54c6593557ebb87066189a))
* **main:** release 0.8.1 ([#32](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/32)) ([7bc236b](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/7bc236bf6080f3dd826190b319f9795715c221a4))
* **main:** release 0.8.2 ([#34](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/34)) ([ecbaa33](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/ecbaa33d75b294f0c738dbfbf69d09f08c06145a))
* **main:** release 0.9.0 ([9631920](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/96319204960376fb0947f54edce8366f925cb0c7))
* replace the app icons with a live-transcribe glyph ([#42](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/42)) ([cc0b51f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/cc0b51f8357c9fec5720ce0ac0ad43d3da1e146a))


### Refactoring

* consolidate process seams ([#83](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/83)) ([a5ec5a1](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/a5ec5a1d93e7404cffedc6272cfdeffa699f5e0e))
* move model selection to environment setup ([#95](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/95)) ([7bbae4e](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/7bbae4ef86633d6ffb9bc47e589103df2d0290a3))


### Documentation

* clarify Plaud independence ([#99](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/99)) ([dc07f69](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/dc07f69a2daa0f37c4a0a9d7de209063b0f42060))
* refresh AGENTS.md repository layout ([#88](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/88)) ([32d61c0](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/32d61c003efa1b1c29442f77ce9164f09e359528))


### CI / Build

* add a manual caller workflow for release-artifact ([#16](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/16)) ([109886d](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/109886de4851f81ead1c551fabe4c29840d74755))
* attach a self-contained exe zip to releases instead of the MSIX ([#14](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/14)) ([4d95934](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4d959349179a917c585fff8c6ee0d3f006c3e37b))
* cache NuGet packages and cancel superseded PR runs ([#87](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/87)) ([78bd6fd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/78bd6fd826727fe6423c2ed986415ebf93521fe6))
* create releases from existing tags without target_commitish ([#17](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/17)) ([90e7ff9](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/90e7ff9bd4646bfbc899428b2260340807eaf9e1))
* **deps:** bump actions/cache from 4 to 6 ([#90](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/90)) ([94f9050](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/94f90509b089b44c4b484ad1ec1f3a8cebba7bd2))
* **deps:** bump actions/setup-dotnet from 5 to 6 ([#11](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/11)) ([b5c8a81](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b5c8a81bdb298232da8e9bc0409247e63616bc3d))
* let release-please read its config file instead of bypassing it ([#12](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/12)) ([f869029](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f869029463e44d33c9b680dd42ed3f9828ca7dde))

## [0.16.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.15.0...v0.16.0) (2026-11-30)


### Features

* add a default input directory for local file input ([#92](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/92)) ([9350003](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/935000353ff0687609b64aeaa92239b6f98ee6f8))
* add fluent icons to app UI ([#108](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/108)) ([de42946](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/de42946ef0b632ff7a2f62c01695ec9257fe7064))
* add model download details and custom storage ([#93](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/93)) ([1557b09](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/1557b09ee3681ebbe090799ea95add372631a056))
* always store local imports as FLAC ([#103](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/103)) ([f8a1e1d](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f8a1e1d95b1b9318f2808949d4dd450c68720533))
* cancel a running transcription job ([#85](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/85)) ([b7e8a56](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b7e8a56280a9944a51e0240be5dbcb6bf270305a))
* complete MSIX Store assets and metadata ([#100](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/100)) ([b9dc2dc](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b9dc2dc0c2bccd09d0330c27721a69937438e45b))
* distribute framework-dependent MSIX ([#98](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/98)) ([d71f969](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d71f969b7d3c14918e7b012b3543d0aab9c0fb31))
* name speakers before summarization ([#94](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/94)) ([14af983](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/14af983f8293cd406c5367a347497254a842f8e1))
* offer the profile's speaker names as suggestions in the naming dialog ([#74](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/74)) ([e467240](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/e467240edf18069e7223a8deb5a885cc38c5fbd0))
* open the window maximized and stretch the pages to the full width ([#81](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/81)) ([b3b4762](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b3b47622381c944dbc3e4bd8424332333c38270e))
* remember the workbench's input source to skip the source step ([#78](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/78)) ([b2438fa](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b2438fac00cb2f83e445a1fdc42dc7d64df37969))
* restructure the workbench around profiles ([#72](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/72)) ([4fed09d](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4fed09da584a7f6d3d5682d45db1411e1907943c))
* resumable downloads with progress ([#84](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/84)) ([26254cc](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/26254cc90cd539597439fc7d88b9f0e90a18b2bd))
* show the profiles and environment settings as pages, not dialogs ([#76](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/76)) ([edf9bfc](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/edf9bfcfa4e66decf876eed16c25160a695a6e08))
* use checkbox for profile audio enhancement ([#104](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/104)) ([e18e545](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/e18e545bfc5e5094d61df0f0514df69ce3f0bb29))
* use On/Off toggle for audio enhancement ([#106](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/106)) ([6ef80e6](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/6ef80e65be789d5bea0e63020401760f1bd568d8))


### Bug Fixes

* enforce subprocess timeouts ([#82](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/82)) ([4374aad](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/4374aadf9099799d7c53452d140c1520da69d4c9))
* keep speaker name controls with their list ([#96](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/96)) ([97f2375](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/97f237531ebed8457b19a0c8efb5852122290cbd))
* make audio enhancement explicitly on or off ([#97](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/97)) ([63ff27b](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/63ff27be9a6b818dd02ac960d93544bab3c75783))
* make development builds self-contained ([#102](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/102)) ([240b66e](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/240b66e66d63aea3fc87b48a628ee670bc2e5186))
* make the settings page overlay opaque ([#77](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/77)) ([cd4ff52](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/cd4ff521f92195a5c4408f803dab8c1a695ebe5c))
* place the speaker-name add/remove controls next to the list ([#91](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/91)) ([d310270](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d310270e5b53dce7c236a5da003a033200a40aa6)), closes [#80](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/80)
* rename profile management buttons ([#105](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/105)) ([d5212e1](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/d5212e171fd65bcb12de6b1144d764a5a76c5096))
* rename settings file to transcribe.json ([#107](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/107)) ([5d392cd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/5d392cd677ae51f1331223fa924ca6baf7748c0b))
* resolve solution build warnings ([#101](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/101)) ([2dfd6c4](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/2dfd6c4fc86e2d400823d479b3dc28dfb1c8c11f))
* stop the settings dialogs cutting off their content ([#75](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/75)) ([f078acd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f078acd0894c08f333d354b7c973bdcd0619859c))
* stop the wizard from wiping the saved Hugging Face token ([#89](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/89)) ([c5d2624](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/c5d2624a1e72017658513c4b994988a868493abb))
* verify download checksums ([#86](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/86)) ([01cab0f](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/01cab0fe652e6975c0a9c939e3e8f19fd819c00f))


### Refactoring

* consolidate process seams ([#83](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/83)) ([a5ec5a1](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/a5ec5a1d93e7404cffedc6272cfdeffa699f5e0e))
* move model selection to environment setup ([#95](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/95)) ([7bbae4e](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/7bbae4ef86633d6ffb9bc47e589103df2d0290a3))


### Documentation

* refresh AGENTS.md repository layout ([#88](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/88)) ([32d61c0](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/32d61c003efa1b1c29442f77ce9164f09e359528))


### CI / Build

* cache NuGet packages and cancel superseded PR runs ([#87](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/87)) ([78bd6fd](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/78bd6fd826727fe6423c2ed986415ebf93521fe6))
* **deps:** bump actions/cache from 4 to 6 ([#90](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/90)) ([94f9050](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/94f90509b089b44c4b484ad1ec1f3a8cebba7bd2))
* **deps:** bump actions/setup-dotnet from 5 to 6 ([#11](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/11)) ([b5c8a81](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/b5c8a81bdb298232da8e9bc0409247e63616bc3d))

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


## [0.6.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.5.0...v0.6.0) (2026-11-25)


### Features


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

* replace the Python CLI with a WinUI 3 app and setup wizard ([#10](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/10)) ([bb145e6](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/bb145e6723a780390d929b42e87ef06fc57edb49))


### Bug Fixes

* normalize three-part appxmanifest versions in the MSIX build ([#13](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/13)) ([41446c9](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/41446c98461b6dd813cc1f117aa0211efe6ca703))


### CI / Build

* let release-please read its config file instead of bypassing it ([#12](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/12)) ([f869029](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/f869029463e44d33c9b680dd42ed3f9828ca7dde))

## [0.2.0](https://github.com/JohannesHolzhaeuer/transcribe-local/compare/v0.1.0...v0.2.0) (2026-11-23)


### Features

* doctor subcommand checks and provisions the local toolchain ([#5](https://github.com/JohannesHolzhaeuer/transcribe-local/issues/5)) ([51ba312](https://github.com/JohannesHolzhaeuer/transcribe-local/commit/51ba3129afd95215ae81c97c267940c80facf5ed))
