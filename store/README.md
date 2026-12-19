# Store listing material

Everything the Microsoft Store listing of Sonolocal needs, versioned with the
app. The Store listing is filled in by hand in Partner Center (the listing is
not part of the package); this folder is the source to copy from.

| File | Content |
|---|---|
| `listing.md` | The texts: description, short description, product features, search keywords, system requirements, screenshot captions |
| `images/app-icon-300x300.png` | The app tile icon of the Store listing (from `src/Sonolocal/Assets/Square310x310Logo.scale-400.png`) |
| `images/store-logo-9x16-1440x2160.png` | The 9:16 poster art of the Store logos (the icon tile and the app name on a gradient of the brand colour) |
| `images/store-logo-1x1-2160x2160.png` | The 1:1 box art of the Store logos (the same design, square) |
| `images/hero-1920x1080.png` | The 16:9 hero art (the app icon on a gradient of the brand colour, no text) |
| `screenshots/*.png` | The desktop screenshots (1920 x 1128 px, the app window on a 1920 x 1200 display at 150 % scaling) |

The screenshots show a fictional demo library (a team sync, a doctor's
visit, an interview, a lecture, a client call and a voice memo); no real
recording is in them.

## Where each item goes in Partner Center

1. **Packages** (`Submission > Packages`): upload the Store submission
   package `Sonolocal_<version>.0_x64.msixupload` - the artifact
   `sonolocal-store-<tag>` of the `release-artifact` workflow of the GitHub
   release (built and validated there; see `README.md` in the repository
   root). The package is unsigned: the Store signs it during certification.
2. **Properties** (`Product > Properties`): the category (for example
   *Productivity*); the privacy policy: answer *Yes* to "accesses, collects
   or transmits personal information" (the app processes the user's
   recordings) and enter the URL of `PRIVACY.md` in the repository
   (`https://github.com/JohannesHolzhaeuer/sonolocal/blob/main/PRIVACY.md`);
   the website (the repository URL) and the support contact info (the
   GitHub issues URL); the age rating questionnaire (no content of any
   kind); and the additional system requirements from `listing.md`.
3. **Store listings** (`Product > Store listings > English (United States)`):
   - Description, short description, product features and "What's new"
     (empty for the first release): copy from `listing.md`.
   - Additional information: the search keywords, the copyright and
     trademark info and the (empty) additional license terms of
     `listing.md`; "Developed by" stays empty.
   - Desktop screenshots: upload the files of `screenshots/` in the order of
     `listing.md` (the first one is the large picture of the listing) and
     enter the captions.
   - Store logos: the 9:16 poster art
     (`images/store-logo-9x16-1440x2160.png`), the 1:1 box art
     (`images/store-logo-1x1-2160x2160.png`) and the 1:1 app tile icon
     (`images/app-icon-300x300.png`); the 16:9 hero art
     (`images/hero-1920x1080.png`, no text).
4. **Pricing and availability**: the markets and the price (free).
5. **Submission options** (`Submission > Submission options`): paste the
   notes for certification from `listing.md` - they tell the testers that
   the app needs the internet on first start to download its tools and
   models, which models make a quick test, and that no account is needed.
   Then **Submit for certification** (allow up to three business days).

## Regenerating the images

- `images/app-icon-300x300.png` is the app icon scaled to 300 x 300 px.
- `images/hero-1920x1080.png` is the same icon (520 x 520 px, rounded
  corners) centred on a diagonal gradient from the brand colour (`#0F6F6F`,
  sampled from the icon) to a darker shade of it, with no text.
- `images/store-logo-9x16-1440x2160.png` and
  `images/store-logo-1x1-2160x2160.png` show the icon tile (600 resp. 760 px)
  with a soft glow and the app name in Segoe UI Semibold below it, on the
  same gradient; the group ends at 64 % of the height so that it stays in the
  top two-thirds (the Store may lay text over the bottom third).
- Redo all of them when the app icon changes.
- The screenshots were captured from the app window only (no taskbar) on a
  1920 x 1200 display at 150 % scaling with a maximized window, which gives
  1920 x 1128 px - above the Store minimum of 1366 x 768. Take them again
  when a page changes noticeably.
