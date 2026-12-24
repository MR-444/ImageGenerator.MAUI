## New

- **Structure editor: draw your layout.** Drag on the empty canvas to draw an object or text box, and hold Shift to draw over other boxes. Boxes have handles on their edges as well as their corners. **Undo** and **Redo** (Ctrl+Z, Ctrl+Y or Ctrl+Shift+Z) cover every caption field and element. **Duplicate** (Ctrl+D), **Forward** and **Backward** work on the selected element, the arrow keys move it, and Delete removes it. Clicking again selects the box below
- **Structure editor: a gallery image behind the boxes.** **Edit structure** on a gallery image opens the editor with the saved caption and the picture under the boxes, with an opacity slider. The prompt box keeps its content until you click Apply
- **MOSS-Image layouts.** With a MOSS workflow selected, the structure editor writes MOSS's own JSON: caption, style tags, canvas type, palettes and characters. Opening a prompt in the other format offers to convert it, from Ideogram to MOSS and back. **Save JSON** in MOSS mode exports centred pixel boxes, ready for other MOSS tools. The sample workflow is `moss_image_t2i-Sample.json`
- **Ideogram 4.6 reference-to-image sample workflow.** Builds a new picture from up to five references instead of editing image 1. The README explains when to use it and when to use multi-image edit
- **Image metadata is removed before an image leaves for a remote service.** Images sent to Replicate, CivitAI and OpenRouter vision models lose GPS and camera data, comments and embedded prompts. ComfyUI and Ollama still get the file as it is. GIF and TIFF files still reach CivitAI unchanged
- **About page** with the Emberforge flame, links to GitHub, the release notes and the third-party notices, and a button that copies the version info for bug reports. It also has a small secret. The version is now shown at the bottom of the menu too
- **Finished images fade in.** All animations follow the *Animation effects* setting in Windows

## Changes

- **Larger canvas** in the structure editor, in the shape of the target aspect ratio. In a low window the page scrolls instead of hiding the canvas
- **The structure editor asks before edits are lost:** when you go back, jump to another page or close the window, and when Apply would replace a prompt it could not load completely
- **Server addresses are checked in Settings.** A ComfyUI or Ollama address that cannot work, such as `localhost:8188` without `http://`, shows a message under its field. Spaces around an address are ignored
- **CivitAI:** a large render is fitted under the size limit by JPEG quality, and its size in pixels stays the same. An animation that would have to be converted is refused instead of being posted as a still image
- **Pollinations** needs its own key before Generate is enabled, and refuses a seed it cannot use, so the saved metadata always states the real seed

## Fixes

- **Crash when the Windows file picker fails.** The error is now shown in the status line, for input images and for the reference image on the idea page
- **MOSS workflows that write their own prompt:** plain text from the prompt box ended up in the negative prompt
- **ComfyUI:** a job has one time limit for waiting and collecting its result, so an image that finished while the connection was lost is still picked up. Canceling also works while a job is being queued
- **ComfyUI pickers** no longer overwrite the size inputs of a workflow when another node supplies them
- **Wrong aspect ratio in the metadata** of ComfyUI workflows that set their own size, such as img2img
- **A forgotten API key stays forgotten,** even when a save was still running. If Windows refuses to delete a key, the app says so
- **The selected element** is highlighted in the structure editor's list again
- **Structure editor in a narrow window:** the left pane was cut off at a width of about 970 pixels
- **Smaller ones:** a late progress report could overwrite the status of a finished job, unusable window positions were saved, and a failed model-list load was not retried

## Maintenance

- Packages updated: Refit 18.2.1 (fixes GHSA-9j67-h845-c745), .NET MAUI 11.0.20, Microsoft.Extensions.Http.Resilience 11.1.0, Microsoft.Extensions.Logging.Debug and System.IO.Hashing 11.0.1. For the tests: FluentAssertions 8.12.1 and Microsoft.NET.Test.Sdk 18.13.0
- A test now checks that all of the app's services can be created
- Removed leftovers of old settings formats

### Automation ids (UI test scripts)

- Added: `AboutFlame`, `AboutVersionLabel`, `AboutGitHubButton`, `AboutReleaseNotesButton`, `AboutNoticesButton`, `AboutCopyVersionButton`, `AboutStatusLabel`, `MenuVersionLabel`, and ids for the new structure editor controls, all starting with `Editor`

## Good to know

- **Plain text and MOSS:** in a MOSS workflow that generates its own prompt, text from the prompt box is not used. Send a MOSS caption from the structure editor instead
- **First start of a new version is slower**: the single-file exe unpacks its runtime (about 390 MB) to `%TEMP%\.net\Emberforge\` once per version. Folders left by older versions can be deleted while Emberforge is closed
