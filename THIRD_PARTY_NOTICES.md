# Third-party notices

## Ideogram magic-prompt system prompt

`ImageGenerator.MAUI/Resources/Raw/PromptBuilder/edit-instruction-caption.md` is the `[SYSTEM]`
section of `src/ideogram4/magic_prompt_system_prompts/image_to_image_v1.txt` from Ideogram's
model code repository (https://huggingface.co/ideogram-ai/Ideogram-4.6-dev-code), copied without
changes. The `[META]` header of the original file is not included.

Licensed under the Apache License, Version 2.0: https://www.apache.org/licenses/LICENSE-2.0

The rules in `ImageGenerator.MAUI/Core/Domain/Ideogram/InstructionCaption.cs` mirror the
instruction-caption checks of `src/ideogram4/caption_verifier.py` and the reply handling of
`extract_instruction_caption` in `src/ideogram4/magic_prompt.py` from the same repository.
