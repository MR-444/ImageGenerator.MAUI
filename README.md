# Emberforge

A Windows desktop app (.NET MAUI) for generating images through several backends, with LLM-assisted prompt tools on top.

The repository and project are named `ImageGenerator.MAUI`; the app and the shipped binary are called Emberforge (`Emberforge.exe`).

![Main page](<documents/MainPage_Screenshot 2026-12-07 095250.png>)

## Features

- **Image providers:** Replicate (Flux 1.1 Pro / Ultra, Flux 2, GPT Image, Nano Banana 2, Ideogram V4), Pollinations, and your own ComfyUI server. **Refresh Models** loads each provider's current model list.
- **ComfyUI workflows as models:** every API-format workflow in the workflows folder shows up as a model, with up to five input images. See [ComfyUI](#comfyui).
- **Ideogram 4.6 on ComfyUI:** text-to-image, img2img and multi-image edits, with an **Edit helper** that turns a short request such as *remove the bicycle* into an Ideogram instruction caption. See [Ideogram 4.6](#ideogram-46).
- **Describe an idea:** turns a plain idea or a reference image into a prose prompt, and optionally into an Ideogram structured (JSON) caption.
- **Structure editor:** a visual editor for Ideogram structured captions. You place element boxes on a grid, and *Enrich from layout* rewrites element descriptions from their positions.
- **Mutation engine:** makes batches of one-change variants of a structured caption. The default mode is deterministic and offline. AI mode lets you steer mutations in plain language and breed new captions from favourites.
- **Gallery:** shows saved images with their metadata. From there you can *Use as input*, *Remix*, mutate, or post to CivitAI.
- **CivitAI posting:** publishes finished images, optionally into a model's gallery.
- **Reproducible output:** each saved image embeds its prompt and parameters (PNG `Comment` / EXIF `UserComment`).
- **Generation:** a queue with per-job cancel, and batch runs from a `.txt` file of prompts.

![Gallery](<documents/Gallery_Screenshot 2026-12-07 095719.png>)

## Getting started

Download `Emberforge.exe` from the latest [release](https://github.com/MR-444/ImageGenerator.MAUI/releases). It is a self-contained single file and needs no installer or runtime. The exe is unsigned, so on first run Windows SmartScreen shows *"Windows protected your PC"*: choose **More info → Run anyway**.

On the first start of each new version, the exe unpacks its runtime (about 440 MB) to `%TEMP%\.net\Emberforge\`, so that start is slower. Folders left by older versions are not removed automatically; you can delete them while the app is closed.

### Settings

The Settings page holds connections only: API keys, server URLs, and a few switches. Each tool picks its own model on its own page. Keys are stored per provider in Windows secure storage.

| Connection | Used for | Where to get it |
|---|---|---|
| Replicate | Image generation | [replicate.com/account/api-tokens](https://replicate.com/account/api-tokens) |
| Pollinations | Image generation (a key is required) | [auth.pollinations.ai](https://auth.pollinations.ai) |
| ComfyUI | Image generation on your own server: base URL, optional `Authorization` header | your server |
| Ollama | Local text and vision models for the prompt tools: base URL | your server |
| Anthropic | Claude models for the prompt tools (text only) | [console.anthropic.com](https://console.anthropic.com) |
| OpenRouter | Hosted text and vision models for the prompt tools; *Free models only* limits every OpenRouter list to free models | [openrouter.ai/keys](https://openrouter.ai/keys) |
| CivitAI | Posting images (needs the Media Write scope) | [civitai.com/user/account](https://civitai.com/user/account) |

Replicate, Pollinations, Anthropic and OpenRouter (except free models) bill per request. ComfyUI and Ollama run on your own hardware.

### Folders

- **Data folder:** `Pictures\Emberforge\` by default. You can change it under Settings → Output. It contains `pictures\`, `json-prompts\`, `comfy-workflows\`, `mutation-library\` and `prompt-builder\`.
- **Log:** `%LOCALAPPDATA%\Emberforge\app.log`. It rolls over at 5 MB and keeps 5 archives.

## ComfyUI

Emberforge talks to a [ComfyUI](https://github.com/comfyanonymous/ComfyUI) server that you run, either on localhost or on your LAN (start ComfyUI with `--listen`). Don't expose the port to the internet. The app doesn't build graphs; it uses workflows that you export.

1. In ComfyUI, use **Workflow → Export (API)**. A normal save produces the UI format, which the app rejects with a message.
2. Save the JSON in `<data folder>\comfy-workflows\`. Each file becomes a model, and the folder is rescanned on launch and on Refresh Models.

When a job is queued, the app patches a copy of the graph; the file on disk is never changed:

- **Prompt:** written into the lowest-id `CLIPTextEncode`. In structured mode it goes into `Ideogram4PromptBuilderKJ` or a JSON-literal `CLIPTextEncode` instead.
- **MOSS-Image:** in a workflow whose `CLIPLoader` has `type: "moss_image"`, the prompt goes into the `CLIPTextEncode` wired to the sampler's positive input. If that text comes from other nodes, plain text is not written and the workflow uses its own prompt; a structured layout replaces it. **Edit structure…** then builds a MOSS layout and offers to convert Ideogram JSON (and the reverse for Ideogram models). In the prompt box the boxes stay on a 0–1000 grid (`relative_1000`); when the job is sent they become MOSS's pixel coordinates for the size being rendered. This needs an empty latent whose width and height are numbers or come from a `ResolutionSelector`. A native layout with `abs_centralized` boxes is sent unchanged.
- **Seed:** every literal `seed` / `noise_seed` is re-rolled.
- **Resolution:** aspect ratio and megapixels go into a `ResolutionSelector`, if the workflow has one. The resolution is remembered per workflow. Values above 4 MP (up to 16) are offered only up to the megapixels the workflow was exported with. A workflow that scales its input image with a single `ImageScaleToTotalPixels` gets the megapixel picker only; other workflows without a `ResolutionSelector` show neither picker.
- **Quality preset:** a picker appears for a single `CustomCombo`.
- **File names:** `%date:…%` tokens in file names are expanded by the app.
- **Shown, not editable:** the checkpoint or diffusion model baked into the workflow is displayed and recorded in the image metadata.

At minimum, a workflow needs a `CLIPTextEncode` with literal text and a `SaveImage`.

The app also handles a few special cases:

- **Input images:** a workflow with `LoadImage` nodes shows the Input Image card, with one slot per `LoadImage`. Image *k* goes to the `LoadImage` wired into an input named `image_k` (otherwise slots follow node ids), and empty slots are removed from the graph together with their links. A slot also takes the nodes whose title carries the same `[slot k]` marker as its `LoadImage`, such as the scale and encode nodes of a reference chain. Images up to 4096 px are uploaded as they are; a PNG stays lossless.
- **Strength:** an img2img workflow (an input image VAE-encoded into the starting latent, exactly one literal `denoise`) gets a Strength slider that starts at the workflow's value.
- **Edit helper:** an edit workflow (an input image reaching an input named `image_k` or a `ReferenceLatent` node) gets the Edit helper. It turns a short request such as *remove the bicycle* into an Ideogram instruction caption, using a vision model (Ollama or OpenRouter) and Ideogram's image-to-image system prompt.
- **Upscaling:** a `LoadImage` workflow whose file name contains *upscale* is the target of **Upscale after render**. The finished render is fed into it, and both files are kept (the second with an `_upscaled` suffix). If the workflow has a single literal `upscale_by`, a factor picker appears.
- **Krea-2 LoRAs:** a workflow whose `CLIPLoader` has `type: "krea2"` gets a LoRA picker and a strength slider. The list comes from the server's `/models/loras`, and the LoRA is injected as `LoraLoaderModelOnly`. The catalog lists every file in `models/loras` without compatibility labels, so pick only LoRAs trained for Krea-2.
- **SageAttention:** an optional Settings switch injects the KJNodes SageAttention patch into compatible model loaders. This requires KJNodes and the `sageattention` library on the server.
- **Free GPU memory after rendering:** an optional Settings switch that unloads ComfyUI models when idle, so Ollama has VRAM.

Sample workflows are in [`comfy-workflows/`](comfy-workflows/) (Ideogram 4, Ideogram 4.6, Krea-2, Moss-Image, upscale). Each one needs the model files it references on your server.

### Ideogram 4.6

The Ideogram 4.6 samples use ComfyUI's built-in nodes and need **ComfyUI v0.48.0** or newer, with the model `ideogram_4.6_bf16.safetensors`, the Ideogram 4 text encoder `qwen3vl_8b_fp8_scaled.safetensors` and the Flux.2 VAE `flux2-vae.safetensors`. No custom nodes are needed.

| Workflow | What it does |
|---|---|
| `Ideogram46-Sample` | Text to image, aspect ratio and up to 16 MP. On an RTX 4090: 4 MP about 45 s, 8 MP about 2.5 min, 16 MP about 9 min. |
| `Ideogram46-Img2Img-Sample` | Redraws one input image at about 4 MP; the **Strength** slider sets how much changes. The prompt describes the image you want, not a change. The effect is weak on 4.6, so a restyle works better as an edit. |
| `Ideogram46-Edit-Sample` | Edits one image. The result has the size of the input. |
| `Ideogram46-Edit-Multi-Sample` | Edits image 1 using up to four more reference images (*put the jacket from image 2 on the person in image 1*). Images 2 to 5 are scaled to 1 MP each. |
| `Ideogram46-RefToImage-Sample` | Builds a new image from up to five reference images (*the people from images 1 to 3 in the forest from image 4*). You set the size with the aspect-ratio and megapixel pickers; every reference, image 1 included, is scaled to 1 MP, and nothing is copied back from image 1. Name each reference as *image k* in the caption: a plain sentence such as *combine all images* uses only some of them. |
| `Ideogram46-Edit-Upscale-Sample` | Upscales a small image with `4x-UltraSharp.pth` first, then edits it at about 4 MP. |

**Multi-edit or ref-to-image?** Ask whether image 1 should still be the same photo afterwards: same framing, same size, and the pixels you did not ask to change left as they are.

- **Yes: `Ideogram46-Edit-Multi-Sample`.** Image 1 is the scene and the other images supply parts for it: *posters on the wall in image 1 showing images 2 to 5*, *the jacket from image 2 on the person in image 1*, *the logo from image 2 on the mug in image 1*. Snapback copies everything the edit did not change back from image 1.
- **No: `Ideogram46-RefToImage-Sample`.** The result is a new picture: *the people from images 1 to 5 together in the forest from image 4*, *the product from image 1 on a kitchen counter*, or anything in a different aspect ratio. No image has to survive, so you pick the size.

**Adding a person in an edit? Ask for them big.** An edit keeps the framing of image 1, so a person added to it is drawn at the scale of the scene. Their face then covers only a few dozen pixels and comes out warped. In the caption, say how large they are: *stands in the foreground close to the camera, seen from the knees up, filling two thirds of the frame height, face large and in focus*. In tests, faces 25 to 60 px tall came out warped in 8 of 9 renders; asked for big (faces about 120 px tall at 2 MP), they came out clean in 4 of 4. If the person has to stay small, as in a crowd or a wide shot, use ref-to-image instead.

Ideogram 4.6 takes edit prompts literally: *Remove the bicycle* can leave its basket behind, and an unquoted sign text gets its full stop painted. The **Edit helper** in the Input Image card (edit workflows only) sends the input images and your short request to a vision model (Ollama or OpenRouter), with Ideogram's own image-to-image system prompt. It writes back an instruction caption that lists what changes and what stays, and quotes text exactly. Read and correct it before Generate; **Restore request** brings your words back. On Ollama, `qwen3.8` and `gemma3:27b` work well; `qwen3-vl:32b` always thinks and runs into the timeout.


## Prompt tools

Describe an idea, the mutation engine's AI mode, and the structure editor's enrichment each have their own provider and model choice: Local (Ollama), Anthropic or OpenRouter. Image observation in Describe an idea and the Edit helper use Ollama or OpenRouter (vision models). Each tool remembers its choice.

**Describe an idea** runs up to three passes:

1. Observe a reference image (image mode only).
2. Write a prose prompt that works with any model.
3. Optionally, map the prose onto an Ideogram structured caption.

You can replace the bundled instructions for each pass with your own files in `<data folder>\prompt-builder\`: `image-observation.md`, `vpe-prompt.md` and `system-prompt.md` (and `edit-instruction-caption.md` for the Edit helper). The files are read fresh on every run, and a `README.txt` in that folder explains them.

**Mutation engine** works on any Ideogram structured caption:

- **Axes:** each run changes one axis. *LOOK* covers style and ornament; *SCENE* covers background, placement and element presence.
- **Deterministic:** the default mode is seeded, offline and needs no key. Per-element slot tags control what a mutation may change, and the subject's identity is kept.
- **AI mode:** steer mutations in plain language, or breed new captions from selected variants.
- **Testing variants:** render a batch at one fixed seed so only the change differs, then pick winners in the gallery and *Remix* one.

**Enrich from layout** (in the structure editor) works in two steps:

1. A deterministic pass computes each element's geometry: relative position, contact, background band and overlap.
2. The LLM rewrites each description to match.

You review the result before and after for each element, then accept or discard it.

![Structure editor](<documents/Ideogram_structure_editor_Screenshot 2026-12-24 213800.png>)

## CivitAI posting

With **Post to CivitAI** checked, each image is posted after it is saved, optionally into a model's gallery (paste the model URL or version id). The prompt, seed and model are attached as structured data, because CivitAI ignores file metadata on API uploads. Posting never blocks or fails the generation, and the checkbox is off on every launch. Gallery images can also be posted afterwards.

The upload goes through CivitAI's [MCP server](https://mcp.civitai.com/), plus one direct API call that creates the post.

## Building from source

Requirements: Windows 10 1809 or later, the .NET 11 SDK, and the MAUI Windows workload (`dotnet workload restore`).

ImageSharp 4 is a licensed build. Supply the key through the `SIXLABORS_LICENSE_KEY` environment variable / MSBuild property, or a local `sixlabors.lic` (git-ignored).

```bash
git clone https://github.com/MR-444/ImageGenerator.MAUI.git
cd ImageGenerator.MAUI
dotnet build ImageGenerator.MAUI.sln
dotnet test ImageGenerator.MAUI.sln
```

For the release exe, run `powershell -File ./publish.ps1`, or `pwsh ./publish.ps1` with PowerShell 7. It writes `ImageGenerator.MAUI/bin/Release/net11.0-windows10.0.22621.0/win-x64/publish/Emberforge.exe`.

Stack: .NET MAUI 11 (Windows), CommunityToolkit.Mvvm, Refit + `System.Text.Json`, Microsoft.Extensions.Http.Resilience, SixLabors.ImageSharp 4, NLog, plain `HttpClient` for Anthropic / Ollama / OpenRouter. Tests use xUnit, Moq and FluentAssertions.

## Known limitations

- The gallery has no delete, rename or search. Manage files in Explorer; the gallery picks up changes within about a second.
- Windows only; other platforms are not built or tested.

To report a problem, [open an issue](https://github.com/MR-444/ImageGenerator.MAUI/issues). Include the relevant lines from `%LOCALAPPDATA%\Emberforge\app.log` and what you were generating.

## License

MIT, see [LICENSE](LICENSE).
