# Structure editor: analysis and phased plan

Written 2026-12-24. Update the status table and the phase's checklist when a phase completes.

Before each phase is committed: the full test suite passes, and an OpenCodeReview delegate review
(`/open-code-review:delegate-review`) of the uncommitted changes has no open findings.

| Phase | Content | Status |
|---|---|---|
| 1 | Repairs + safe package updates | done 2026-12-24 |
| 2 | Background image behind the boxes (gallery first) | done 2026-12-24; input / local image parked |
| 3 | Better drawing | done 2026-12-24 |
| 4 | MOSS-Image as a second format | done 2026-12-24 |
| ~~5~~ | ~~Krea-2 BBOX~~ | dropped 2026-12-24: the krea2-turbo-bbox finetune is not used |

Separate follow-up: Refit 18.2.1, done 2026-12-24 (see [Packages](#packages)).

## Analysis

"Measured" = seen in the running app on 2026-12-24. "Code" = read from the source, not run.
"Docs" = published documentation.

### Canvas size (measured)

With a 2:3 image the canvas grew from 213x320 (window 1300x850) to about 390x585 (maximized,
2293x960 logical screen). Causes, in `IdeogramStructureEditorPage.xaml.cs` and the view model:

- The canvas is fitted into a square whose side is the shorter side of the pane, so landscape
  images waste width.
- The longest side is clamped to 320..720. The 720 cap only matters on taller screens.
- The centre pane gets 1.6 of 4.2 star units (38 %) in the wide layout.
- At the 320 minimum the canvas is larger than its row in a small window and covers the header,
  the aspect ratio picker and the hint text.
- `verticalChrome = 150` is a guess at the header and hint height.
- Code: `_workspaceLayoutMode` starts as `Wide`, so a page that opens wide keeps the XAML columns
  (360,*,380) and `ApplyWideWorkspace` only runs after a mode change. The same window can therefore
  show two different layouts.

### Selection highlight (measured)

Broke with the .NET 11 upgrade (b2ac268, 2026-11-17). MAUI 11 uses the CollectionView2 handler on
Windows; its selection colour is almost invisible on the dark cards. A build with
`UseWindowsCollectionView2Handler=false` showed the highlight again. The gallery defines its own
`Selected` visual state. The list on `MutationEnginePage` is not selectable, so it is not affected.

### Background image (code)

- `GraphicsView` can draw an image under the grid; the generator already holds the input images.
- Useful for a gallery image with its saved caption, and for the img2img workflow.
- The Ideogram edit workflows take an `instruction_caption`, whose entries only have `type` and
  `desc`. There is no bbox field, so a drawn region would have to be turned into words.

### Unsupported JSON (code)

`V4JsonPromptSerializer.Deserialize` skips unknown keys. An `instruction_caption` (or a MOSS layout)
loads as an empty form with "Loaded structured prompt with 0 element(s)", and Apply can then
overwrite the caption.

### MOSS-Image (docs)

Sources: <https://github.com/OpenMOSS/MOSS-Image>,
<https://docs.comfy.org/built-in-nodes/MOSSImageLayoutPrompt.md>

| | Ideogram | MOSS |
|---|---|---|
| Order | y_min, x_min, y_max, x_max | the same (`yxyx`) |
| Units | 0-1000 grid | pixels of the output image |
| Origin | top left | image centre (y grows downward) |
| Scene text | description + background + style | one `summary.caption` |
| Palettes | yes (16 image, 5 per element) | yes (`summary.palette`, `items[].palette`) |

- No image editing or reference images yet. Layout prompts are called experimental.
- Code: with "Structured JSON prompt" ticked, `PatchJsonPrompt` rejects
  `moss_image_t2i-Sample.json`, because it wants an `Ideogram4PromptBuilderKJ` node or a
  `CLIPTextEncode` that already holds JSON.

### Krea-2 (docs)

No official box support found in Krea's API docs or the Krea-2-Raw model card. Community claims that
the stock model partly follows boxes are unmeasured. The krea2-turbo-bbox finetune does support
them, in its own line-based format with x first. Not used here, so the phase is dropped.

### Packages

Already on .NET 11. No new MAUI 11 canvas feature was found, so the editor needs no rewrite.

- Phase 1: Microsoft.Maui.Controls 11.0.10 -> 11.0.20, Microsoft.Extensions.Logging.Debug
  11.0.0 -> 11.0.1, System.IO.Hashing 11.0.0 -> 11.0.1, Microsoft.Extensions.Http.Resilience
  11.0.1 -> 11.1.0.
- **Separate follow-up PR:** Refit and Refit.HttpClientFactory 17.1.0 -> 18.2.1. A major version;
  must be 18.2.1 or later because of GHSA-9j67-h845-c745. Only Replicate goes through Refit. Its client
  reads responses up to 64 MiB instead of 18's 16 MiB, because a prediction can carry its input images.

### Other gaps (code)

- No drawing of a new box with the mouse; Add always places a default box.
- No undo, duplicate, reorder, keyboard nudging, snapping or zoom.
- Boxes resize at the corners only; a box fully covered by another cannot be clicked.
- Back discards changes without a warning.

## Phase 1: repairs

Agreed rules:

- [x] **Canvas sizing and overlap.** Measure the inner `Grid.Row="1"` stage container (Fill/Fill), no
      hardcoded `verticalChrome`. Fit the aspect ratio to (availableWidth, availableHeight) directly,
      not into a square. Let the canvas shrink below 320 in a small window so it cannot cover the
      header, picker or hint. Give the centre pane a larger share in `ApplyWideWorkspace()`, and
      raise or remove the 720 cap.
- [x] **Selection highlight.** The row in `EditorElementsList` draws its own highlight, driven by the
      element's `IsSelected` (a `DataTrigger`). The first rule asked for `VisualStateManager`
      Normal/Selected states like the gallery; those got stuck, see the result below. Do not set
      `UseWindowsCollectionView2Handler=false` in the csproj.
- [x] **Unsupported JSON guard.** `LoadFromJson` recognises JSON that is not a generation caption
      (such as `instruction_caption`), and Apply cannot overwrite it unnoticed.
- [x] **Back warning.** Ask before Back/Cancel discards unsaved edits.
- [x] **Packages.** Only the four safe updates listed above. Refit stays at 17.1.0.

Result (2026-12-24, full suite of 2,163 tests green, checked in the running app):

- Maximized (2293x960 logical screen) a 16:9 canvas is now about 1012x568; the old square fit allowed
  about 585x329. A 2:3 canvas is about 396x594 (was 390x585): the screen height limits it.
- No overlap from the minimum window size (900x600) up. When the window is too low, the workspace keeps
  a minimum height (wide 380, medium 560, narrow 860) and scrolls, so the canvas stays usable.
- Wide layout: side panes take 23 % each, between 340 and 480; the canvas pane gets the rest.
  Medium and narrow layouts share their height proportionally instead of by fixed rows.
- **Deviation from the agreed highlight rule:** the row highlight is a `DataTrigger` on the element's
  `IsSelected`, not a `Selected` visual state. With the visual state, a row created already selected
  (every newly added element) stayed highlighted after another one was clicked: the Windows list
  reported the right selection but never moved that row out of `Selected`.
- The leave question covers every navigation that closes the editor: the page's Back button, the arrow
  in the title bar, and jumps to the main page from the gallery or the mutation page while the editor
  waits in the background. `EditorCloseRule` decides; pushes and flyout switches never ask. The
  listener is removed as soon as the page has left the navigation stack.
- Unsaved means: content differs from what was last loaded, applied or saved to file. This includes
  style text while the style is switched off, and an enrichment preview nobody accepted.
- Apply asks before it replaces a prompt the editor could not load completely: plain text, broken
  JSON, an edit caption, or a caption with fields the editor does not keep.
- With an open Enrich preview, Apply asks before it writes the prompt.
- `null` fields in a caption count as empty. A repeated key counts as not completely loaded.
- Not covered: closing the app window with unsaved edits does not ask.

### Known problems, older than Phase 1 (open)

- [ ] At a window width of about 970 the right edge of the left pane is cut off: in the medium layout its
      column gets narrower than the pane's `MinimumWidthRequest` of 320.
- [ ] "Mutate current prompt" takes an edit caption (or other unknown JSON) as an empty base, because
      `NavigationCoordinator.TryParse` and `MutationEngineViewModel.TryParse` only check that it parses.
      Read from the code, not tried. `V4JsonPromptSerializer.IsGenerationCaption` can tell them apart.

## Phase 2: background image

- [x] **Gallery image.** "Edit structure" on a gallery image opens the editor with the image's saved
      caption and the picture under the boxes. An image without a structured caption is refused there.
- [x] **Opacity slider** for the picture, and a button to remove it.
- [x] **Canvas shape.** The canvas always takes the picture's aspect ratio, also when the picker is on
      Auto. A note says so when the picker would give new images another shape.
- [ ] Parked for later: the img2img input image, or any local image file, as the picture.
- Not for the edit workflows (no bbox in `instruction_caption`).

Result:

- The way leads over the main page, like "Mutate from this", so Back and Apply end at the generator.
- The main page opens the editor only after Shell has finished the jump. During the jump, a new editor
  collided with the removal of one that was still open: the old page stayed visible without its leave
  question. "Mutate from this" uses the same rule.
- The prompt box stays as it is until Apply. Apply asks first when it holds a different prompt.
- The picture is the Windows preview (about 1024 px on the long side), as on the image's detail page.
- With a picture the workspace keeps a larger minimum height (wide 440, medium 650, narrow 1100).

## Phase 3: better drawing

- [x] Dragging on empty canvas draws a box. "Draw" above the canvas picks object or text (default object).
      Less than 10 px or 20 grid units on a side is a stray click. Shift draws over other boxes.
- [x] Handles in the middle of the edges, where the edge is at least 42 px long.
- [x] Undo/redo (buttons, Ctrl+Z, Ctrl+Y, Ctrl+Shift+Z) of every caption field and element, 100 steps. A drag,
      a stretch of typing and a held arrow key are one step each. Picture and resolution are not part of it.
- [x] Duplicate (Ctrl+D), Forward and Backward. The list order is the drawing order, the last one on top.
- [x] Covered boxes: clicking the same place again selects the box below; a drag moves the selected box even
      when others cover it. Its frame and handles are drawn on top of everything.
- [x] Arrow keys move the box by 1, with Shift by 10, while the canvas has the focus. Delete works on the
      canvas and in the list. In a text field every key belongs to the field, Ctrl+Z included.
- [x] Line breaks are always \n in the editor: WinUI's text box writes \r back, which counted as an edit.
- [x] An accepted enrichment follows its elements when the list was reordered meanwhile.

## Phase 4: MOSS-Image

The selected model decides the format. The canvas, elements and undo are shared.

- [x] `Core/Domain/Layout/`: MOSS model, reader/writer, rules, and conversion to and from Ideogram.
- [x] Fields: caption, style tags (`meta`), canvas type, image palette; per element label (object,
      character, text), description, text, tags, palette and box. Background, the style card, Mutate and
      Enrich are hidden. MOSS needs a box for every element, so Apply names the missing ones.
- [x] **Boxes stay on the 0-1000 grid** in the prompt box (`relative_1000`, our own name) and become
      `abs_centralized` pixels when the job is sent, so a later change of ratio or megapixels is safe.
      Native pixel layouts are sent unchanged. Save JSON writes pixels.
- [x] **Size:** `ResolutionSelector`'s formula, or the latent's own numbers, rounded down to the 16-pixel
      latent cell. If the size cannot be worked out, the job stops with a message.
- [x] **Patcher:** writes to the `CLIPTextEncode` behind the sampler's positive input, never to the
      negative one. Plain text leaves a workflow alone that generates its own prompt.
- [x] **Wrong format:** Generate refuses and points to the editor. The editor asks "Convert this
      Ideogram prompt to MOSS?" (or the reverse) and lists what is merged, dropped or missing. Cancel
      closes the editor. The prompt box changes only on Apply.
- [x] Pixel boxes are read with the picture's size, else the MOSS workflow's; with neither they are left out.
- [x] An upscale pass of another model gets only the caption.

Checked with a real render (4:3, 1 MP, 1184 x 880): a title and two objects from a converted Ideogram
caption landed in their boxes.

Not included: MOSS image editing, colour or depth control, Mutate and Enrich for MOSS.
