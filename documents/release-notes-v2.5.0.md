## New

- **Ideogram 4.6 edits: Edit helper.** In a ComfyUI edit workflow, type a short request such as *remove the bicycle* and click **Expand edit request**. A vision model looks at the input image(s) and rewrites the request as an Ideogram instruction caption. The caption lists what changes and what stays the same, and quotes text exactly. The caption replaces the request in the prompt box, so you can read and correct it before you click Generate. **Restore request** puts your original words back, and expanding again always starts from them. The helper uses Ideogram's own image-to-image system prompt (Apache-2.0, see `THIRD_PARTY_NOTICES.md`) and has its own vision-model row (Local/Ollama or OpenRouter). It appears only for edit workflows, not for img2img or upscaling
- **Ideogram 4.6 sample workflows** in `comfy-workflows/`: text-to-image (up to 16 MP), img2img, edit, multi-image edit, and upscale-then-edit for small images. They use ComfyUI's built-in nodes and need ComfyUI v0.48.0 or newer, which supports Ideogram 4.6 natively; no custom nodes. See the README's *Ideogram 4.6* section for the model files
- **Several input images per ComfyUI workflow.** A workflow takes one input image per `LoadImage` node, and the Input Image card offers that many. Image *k* goes to the `LoadImage` wired into an input named `image_k`, so image 1 is always the image being edited. Empty slots are removed from the graph, so a workflow built for five references also runs with one. A slot also takes the nodes whose title carries the same `[slot k]` marker as its `LoadImage`, such as the scale and encode nodes of a reference chain. A bad image is named ("Input image 2 cannot be sent: ...")
- **Ideogram 4.6 reference budget** for workflows on the ComfyUI-Ideogram46 node pack (ComfyUI before v0.48.0). Its conditioning node refuses more than 20480 reference tokens, and it only says so after the upload. The app now checks the budget before uploading. Image 1 stays untouched, and images 2 and on are scaled down together until they fit. The core-node samples scale their references themselves
- **Strength slider for img2img.** Shown where an input image is VAE-encoded into the starting latent and exactly one node has a literal `denoise`. It starts at the workflow's own value; about 0.5 keeps the layout and colours, 0.8 keeps little more than the framing. The value is written to the image metadata as `Denoise:`
- **Megapixels above 4 MP** for workflows exported with a higher `ResolutionSelector` value: 6, 8, 12 and 16 MP, up to the workflow's own value. Higher values are marked *slow* or *very slow*
- **GPT image options are remembered per model**: quality, background, moderation, input fidelity and complexity were reset to the app's defaults on every launch

## Changes

- **Aspect-ratio and megapixel pickers only where they do something.** A ComfyUI workflow without a `ResolutionSelector` hides both pickers. One that scales its input image with a single `ImageScaleToTotalPixels` keeps the megapixel picker, starting at the workflow's value. The metadata no longer reports a size the render never used
- **Aspect ratio per model.** Each non-ComfyUI model remembers its own aspect ratio, and switching through Ideogram V4 no longer resets the GPT models to 1:1
- **Input image tiles** show a 512 px thumbnail instead of the full image
- **Ollama default address** is now `http://127.0.0.1:11434`, Ollama's standard address on the same PC. If Ollama runs on another machine and the Settings field was left empty, enter its address there once

## Fixes

- **Input images lost quality for ComfyUI.** Every added image was shrunk to the hosted-model limit (2048 px, JPEG quality 85) before the model was known, so a 2512×1680 PNG came back from an edit as 2048×1370, and the JPEG loss added up through an edit chain. ComfyUI now gets up to 4096 px, and a PNG within that limit is uploaded byte-identical. Hosted models (Replicate) still get the reduced copy, made just before the request
- **ComfyUI server down:** a job failed only after about 1 min 48 s. A 3-second check now runs first and reports "ComfyUI at <url> is not reachable. Is the server running?"
- **Slow LAN connections:** a server name that resolves to an unreachable IPv6 address first cost about 21 s per request. The app now tries the server's addresses in parallel, and the first one that answers wins
- **GPU busy indicator** could show "not busy" while another tool held the GPU
- **Replicate:** timeouts are reported as errors instead of "canceled", and a missing prediction id fails at once instead of after 5 minutes
- **Upscale after render** no longer picks an edit workflow just because its name contains *upscale*: it would have read the render's prompt as an edit instruction
- **CivitAI posts** no longer carry a leftover aspect ratio for models without one (Ideogram)
- **Picker glitches:** a picker could show a reset value after a model or workflow switch. A quality preset that was the workflow's default in one workflow could keep the previous workflow's patch

## Maintenance

- Packages updated: Refit 17.1.0, SixLabors.ImageSharp 4.1.4, Microsoft.Extensions.Http.Resilience 11.0.1, xunit.runner.visualstudio 4.0.2
- Built with .NET 11.0.1: the exe is about 10 MB smaller
- `GeneratorViewModel` split into coordinators (job queue, API keys, model pickers, navigation): 1,587 → about 700 lines
- Code comments rewritten to say what the code does and why
- README: new screenshots and an Ideogram 4.6 section; the `prompt-builder\README.txt` the app writes now lists `edit-instruction-caption.md`

### Automation ids (UI test scripts)

- Added: `EditHelperSection`, `ExpandEditButton`, `CancelExpandEditButton`, `RestoreEditRequestButton`, `EditCaptionProviderPicker`, `EditCaptionModelPicker`, `EditCaptionRefreshButton`, `EditCaptionStatusLabel`, `DenoiseSlider`

## Good to know

- **Vision models for the Edit helper:** the request is long (about 6k tokens). On Ollama, `qwen3.8` (~30 s) and `gemma3:27b` (~40 s) work well. `qwen3-vl:32b` always thinks, even when told not to, and runs into the 5-minute timeout
- **Edits keep the size of image 1.** A small or soft image 1 gives a small or soft result: upscale it first (for example with an upscale-then-edit workflow). Img2img is likewise only as sharp as its input
- **First start of a new version is slower**: the single-file exe unpacks its runtime (about 390 MB) to `%TEMP%\.net\Emberforge\` once per version. Folders left by older versions can be deleted while Emberforge is closed
