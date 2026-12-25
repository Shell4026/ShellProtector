# ShellProtector

[![Downloads](https://img.shields.io/github/downloads/Shell4026/ShellProtector/total?color=6451f1)](https://github.com/Shell4026/ShellProtector/releases/latest)
[![Hits](https://hits.seeyoufarm.com/api/count/incr/badge.svg?url=https%3A%2F%2Fgithub.com%2FShell4026%2FShellProtector&count_bg=%2379C83D&title_bg=%23555555&icon=&icon_color=%23E7E7E7&title=hits&edge_flat=false)](https://hits.seeyoufarm.com)

[한국어](./README.md) | **English** | [日本語](./README.JP.md)

A protection tool that helps prevent VRChat avatars from being ripped and reused without permission.

ShellProtector encrypts your avatar's textures on upload and displays the avatar normally in game **only after you enter your password**. If someone rips the avatar from the cache, its textures stay scrambled, making it much harder to copy or edit and redistribute.

- VCC repository: https://shell4026.github.io/VCC/
- OSC program: [ShellProtectorOSC](https://github.com/Shell4026/ShellProtectorOSC)

## Contents

- [Features](#features)
- [Requirements](#requirements)
- [Installation](#installation)
- [Quick start](#quick-start)
- [Password and key sync](#password-and-key-sync)
- [Options and extra protection](#options-and-extra-protection)
- [Performance](#performance)
- [Security and limitations](#security-and-limitations)
- [Troubleshooting](#troubleshooting)

## Features

- **Texture protection**: Encrypts the main textures of the parts you choose. The original textures stay hidden until the password is entered.
- **Emission protection (optional)**: Choose which emission slots to encrypt.
- **Fallback textures**: By default, viewers see a low-resolution preview before unlock or when Safety blocks shaders.
- **Optional extra protection**: Obfuscate BlendShapes, object names (hierarchy), parameters, and asset names, or enable experimental features (UV0 repacking and vertex encryption) as needed.
- **Non-destructive workflow**: With Modular Avatar (NDMF) installed, encryption runs automatically on upload without modifying your original avatar.

## Requirements

| | Supported |
| --- | --- |
| Unity | 2022.3 |
| VRChat SDK | Avatars 3.1 or later |
| Shaders | Poiyomi 8.x – 11.x (including Pro), PCSS4Poi (not recommended)<br>lilToon 1.3.8 – 2.3.4 |
| Texture formats | RGB24, RGBA32, DXT1, DXT5, BC7 |

- Crunch-compressed textures are converted to DXT1/DXT5 automatically during build.
- **BC7** uses roughly twice as much GPU time and memory as DXT. Use it only for textures that truly need the extra quality.

## Installation

Install ShellProtector using VCC (VRChat Creator Companion).

<img width="1260" height="284" alt="VCC" src="https://github.com/user-attachments/assets/986aebcd-4b7f-4af0-99ba-6ce0cf9da117" />

1. Click **Add to VCC** at https://shell4026.github.io/VCC/, or add this URL in VCC under **Settings → Packages → Add Repository**:
   ```
   https://Shell4026.github.io/VCC/index.json
   ```
2. Open **Manage Project** for your project and add **Shell Protector**.

## Quick start

### Step 1: Set up and upload your avatar

1. Right-click your avatar in the Unity Hierarchy and choose **ShellProtector**.
   - The component is added under the avatar, and the `Body` object (with the face) is registered automatically.
2. Add any other objects or materials you want to protect to **Object list** or **Material List**.
3. Enter a **User password** (up to 16 characters).
4. Upload your avatar as usual.

**If Modular Avatar is installed, you're done.** Your avatar is encrypted automatically on upload.

> Encrypting too many objects can cause lag when loading the avatar in game. It is best to protect only the parts that matter most, such as the face and body.

<details>
<summary>Manual encryption (if you don't use Modular Avatar)</summary>

1. Click **Encrypt!** at the bottom of the Inspector. A copy of your avatar is created and the original is disabled.
2. On the copy's **Shell Protector Tester** component, click **Check encryption success** and verify that the avatar looks normal.
3. Click **Done & Reset**, then upload the copied avatar.

</details>

### Step 2: Unlock your avatar in VRChat (OSC program)

When you first put on the uploaded avatar, it will appear locked. Run the companion OSC program and enter your password to unlock it.

> **ShellProtector 3.0 and later require ShellProtectorOSC 1.7 or later.** Older OSC versions cannot unlock the avatar. Use the **Download latest OSC** button in the Inspector to get the latest version.

1. Download **ShellProtectorOSC**, extract it, and run `ShellProtectorOSC.exe`.
2. Switch to your uploaded avatar in VRChat.
3. Enter the **User password** you set in Unity.

With the default setting (**Sync speed 2**), you only need to enter your password **once**. The key is saved in the avatar, so you can close the OSC program and your avatar will stay unlocked even after restarting VRChat.

## Password and key sync

### Password

- Up to 16 characters.
- A short or easy-to-guess password weakens protection. Use **all 16 characters with a strong, hard-to-guess password**.
- If you change the password and re-upload, you will need to enter the new password once in the OSC program.

### Sync speed

Choose how quickly the key syncs to other players versus how many avatar parameter bits it uses.

| Sync speed | Parameter cost | Keep OSC running? | Notes |
| --- | --- | --- | --- |
| **1** | 13 bits | Yes, while playing | Uses the fewest parameters / Key broadcast menu unavailable |
| **2 (Default)** | 20 bits | Run once | Key saved in avatar / Key broadcast menu available |
| **4** | 35 bits | Run once | Fastest sync / Key broadcast menu available |

The Inspector shows your avatar's current parameter usage and remaining space.

### Key broadcast control menu

Available at **sync speed 2 or higher** and enabled by default. It adds a `ShellProtector` submenu to your avatar's Expressions Menu so you can control when other players receive the decryption key.

- **Key Broadcast**: Turns continuous key broadcasting to others on or off. Enabled by default; your choice is saved across world changes and avatar switches.
- **Sync Once**: Sends the key once to players nearby, then stops broadcasting immediately.

Even while broadcasting is off, **your own view stays unlocked**, and this menu uses no extra sync parameter bits. Set **Install menu in** to place it inside a specific submenu, or leave it empty to add it to the root menu.

![Key broadcast control menu](./Documentation~/key_broadcast_menu.png)

## Options and extra protection

The default settings work well out of the box. Adjust the options below if you need finer control or extra protection.

### Material advanced settings

Click **Material advanced settings** in the Inspector to customize each material individually:

- **Encrypt this material**: Uncheck to skip a specific material on an encrypted object.
- **Texture filter (`Bilinear` / `Point`)**: `Point` is lighter on the GPU, though it can look slightly pixelated.
- **Fallback texture**: Choose white, black, a low-resolution preview (4×4 to 128×128), or **Noise**. Noise skips preview generation. The main texture and encrypted emission show noise until the correct key arrives. Viewers whose Safety settings block shaders see the encrypted texture directly.
- **Encrypt emission**: Select which emission slots to encrypt (Poiyomi `Emission 0–3`, lilToon `Emission 1–2`).
  - Unchecked slots remain untouched—except if an unchecked slot uses an encrypted main texture, in which case it is replaced with a fallback texture so the original does not leak.
  - An emission map that uses the main texture with the same UV settings is protected automatically alongside the main texture at almost no extra cost.
  - Separate emission maps must be power-of-two `RGB24 / RGBA32 / DXT1 / DXT5` textures. (Masks and gradient textures are not encrypted.)

![fallback](https://github.com/user-attachments/assets/d3ca69b0-ff08-4793-a4e4-73269bc8efd3)

### Obfuscation options

These options hide the internal structure of your avatar so it is harder to inspect or edit if ripped.

| Option | Default | What it protects | Good to know |
| --- | --- | --- | --- |
| **BlendShape obfuscation** | `Body` auto-added | Renames and shuffles facial/mesh BlendShapes. | **Preserve MMD BlendShapes** is on by default so MMD worlds keep working. |
| **Split BlendShapes** | Off | Splits each expression into multiple BlendShapes so originals are harder to recover. | Can increase mesh size and animation data. |
| **Reorder vertices** | On | Shuffles vertices on meshes that use encrypted materials, making it harder to transfer data by vertex index. | Skips Cloth, additional vertex streams and unreadable meshes. Turn this off for shaders that rely on vertex IDs. |
| **Material obfuscation** | On | Hides unused Poiyomi material settings in ripped files. | Poiyomi only. Animated properties are kept intact. |
| **Hierarchy obfuscation** | On | Gives every GameObject a random name to hide bone and outfit hierarchy. | Turn off if a gimmick searches for objects by name. (Keeps root `Body` when **Preserve MMD BlendShapes** is on.) |
| **Asset name obfuscation** | On | Gives random names to materials, animations, animator layers/states, menus, and generated assets. | Original project files are untouched. In-game avatar debug menus will also show random names. |
| **Parameter obfuscation** | On | Renames parameters your avatar writes itself using password-based names. | OSC input parameters (such as face tracking) are kept automatically. Add parameters that external OSC apps read (haptics, leashes, etc.) to **Parameters to keep** (supports `*` suffix). |

> **Hierarchy, asset name, and parameter obfuscation** only run on upload or Play mode with Modular Avatar (NDMF). They are not applied by the manual **Encrypt!** button.

### Experimental protection

Optional features for stronger protection (all off by default):

- **Repack UV0 (experimental)**
  - Splits and rearranges the mesh's UV layout along with the main texture, normal maps, and masks.
  - Adds no GPU cost in game, but increases build/upload time.
  - Materials with UV scrolling, decals, or incompatible swaps are skipped automatically, and distant mipmaps or seams may look slightly different.
- **Vertex encryption (experimental)**
  - Slightly distorts the mesh shape on parts drawn only with encrypted materials, and restores the original shape in the shader once unlocked. Ripped meshes remain distorted.
  - Adjust **Strength** to control the distortion. At the default (`0.3`), the avatar is still roughly recognizable while locked.
  - Viewers whose Safety settings disable shaders, or who see the avatar while locked, will see the distorted shape.
  - Parts shared with unencrypted materials, Cloth meshes, tessellation shaders, and lilToon FakeShadow are skipped automatically.

### Advanced options

Expand **Advanced options** in the Inspector if needed. For most users, the defaults are recommended:

- **Default texture filter / Default fallback texture**: Defaults used for materials not customized in Material advanced settings.
- **Small mip texture** *(On by default)*: Reduces memory usage and improves performance. May look slightly different at steep angles.
- **Unlit safety fallback** *(On by default)*: Sets every encrypted shader's Safety Fallback to Unlit.
- **Bind decryption to mesh UV7** *(On by default)*: Ties texture decryption to the avatar's mesh so textures cannot be baked or decrypted without the mesh. (Always on while Vertex encryption is enabled.)
- **Clean the output folder / Delete previously encrypted files**: Cleans generated files in `Assets/ShellProtector/Generated`.

## Performance

Decryption runs while the avatar is rendered on screen, so GPU cost depends on **how much of the screen your avatar covers** and **how many materials are encrypted**.

- **Typical setup (face + body encrypted)**: Adds about **1–3% (Poiyomi)** or **2.5–7% (lilToon)** of a 90 fps VR frame budget—barely noticeable during normal play.
- **All materials encrypted**: Cost multiplies and can cause lag when loading the avatar.
- **Memory**: Increases by about **1 MB** per 2K DXT1 texture. RGB24/RGBA32 barely grow, while BC7 roughly **doubles**. You can check the estimated memory delta directly in the Inspector.

### Tips to keep it light

1. Encrypt **only the parts you really need to protect** (such as face and body) and only the emission slots you need.
2. Prefer **DXT1 or DXT5** texture formats whenever possible. (BC7 costs roughly 2× the GPU time and memory of DXT.)
3. Keep **Small mip texture** enabled in Advanced options (on by default).
4. If you want even lighter rendering, switch individual materials to **Point** filtering in Material advanced settings (may show slight aliasing).

<details>
<summary>Detailed GPU benchmark results</summary>

#### GPU cost by encrypted materials (ms/frame, increase over original in parentheses)

**Face + body encrypted**

| Shader | View | Original | Encrypted | Encrypted + emission |
| --- | --- | --- | --- | --- |
| Poiyomi | Full body | 0.155 | 0.202 (+0.05) | 0.276 (+0.12) |
| Poiyomi | Close-up | 0.310 | 0.480 (+0.17) | 0.619 (+0.31) |
| lilToon | Full body | 0.592 | 0.719 (+0.13) | 0.865 (+0.27) |
| lilToon | Close-up | 1.475 | 1.835 (+0.36) | 2.268 (+0.79) |

**All 23 materials encrypted (stress test)**

| Shader | View | Original | Encrypted | Encrypted + emission |
| --- | --- | --- | --- | --- |
| Poiyomi | Full body | 0.147 | 0.848 (+0.70) | 1.639 (+1.49) |
| Poiyomi | Close-up | 0.299 | 2.074 (+1.78) | 3.895 (+3.60) |
| lilToon | Full body | 0.581 | 1.279 (+0.70) | 2.176 (+1.60) |
| lilToon | Close-up | 1.466 | 3.239 (+1.77) | 5.447 (+3.98) |

- Setup: RTX 3060 Ti (Direct3D 11), i5-12400F, Unity 2022.3.22f1 editor, ShellProtector 3.0.0, Manuka avatar (ChaCha, Bilinear, 2880x2880, no MSAA, full body ~18% / close-up ~48% of screen).
- These are editor measurements for relative comparison; real VRChat sessions and AMD GPUs may differ.

#### GPU cost by texture format (Poiyomi, ms/frame)

| Format | Full body | Face close-up | One material filling the screen | Memory (2 textures) |
| --- | --- | --- | --- | --- |
| Original | 0.934 | 2.152 | 2.673 | |
| DXT1 | 0.994 (+0.06) | 2.661 (+0.51) | 6.182 (+3.51) | 5.3 MB → 8.0 MB |
| DXT5 | 1.001 (+0.07) | 2.667 (+0.52) | 6.173 (+3.49) | 10.7 MB → 13.4 MB |
| RGB24 | 1.019 (+0.09) | 2.880 (+0.73) | 7.267 (+4.54) | 32.0 MB → 32.0 MB |
| RGBA32 | 1.029 (+0.10) | 2.867 (+0.72) | 7.335 (+4.66) | 42.7 MB → 42.7 MB |
| BC7 | 1.121 (+0.19) | 3.268 (+1.12) | 10.082 (+7.37) | 10.7 MB → 21.4 MB |

- Setup: RTX 3060 Ti, Unity 2022.3.22f1, ShellProtector 3.0.0, 3840x2160, locked Poiyomi Pro, face + body 2048 textures (DXT1/DXT5 lightest, RGB/RGBA ~30% heavier, BC7 ~2× heavier).

</details>

## Security and limitations

No protection is 100% unbreakable. ShellProtector is designed to stop **indiscriminate avatar ripping and sharing**, and with a strong password it handles that effectively.

- Someone in the same world who persistently analyzes network traffic can capture the synced key. If you want to limit who receives your key, use the **Key broadcast control menu** to broadcast only when needed.
- Short or guessable passwords weaken security. Always use a **16-character, hard-to-guess password**.

> If you're curious about the encryption layout, key derivation, and shader internals, see the [technical write-up](./HOW_IT_WORKS.md) (Korean only).

## Troubleshooting

If the steps below don't fix your issue, open **Debug → Create bug report** at the bottom of the Inspector and attach the report to [Issues](https://github.com/Shell4026/ShellProtector/issues).
*(Only enable **Include key bytes** when sending the report directly to the developer.)*

### Decryption warnings and build cancellations

ShellProtector repairs missing key bindings where possible after mesh merges and material swaps. Near the end of the VRChat SDK build, confirmed failures such as missing key bindings or damaged encrypted data stop the upload. The error window identifies the affected object and cause.

**Warnings alone allow the upload to continue.** Changes to the FX layout, reordered UV6 data, removed materials and unreadable textures can produce `[ShellProtector]` warnings in the Unity Console. If encryption did not finish or all encrypted materials disappeared, the original assets may be uploaded. Check them with Build & Test before publishing.

- **FX or parameters** — Exclude the key animations and listed parameters from FX optimization, parameter compression and renaming.
- **UV7 or UV6** — Preserve the indicated UV channel and its precision during mesh optimization.
- **Materials or textures** — Exclude the generated materials and textures from shader replacement, resizing and recompression.

### `is not supported texture format!`

Select the texture in Unity and change its format in the Inspector to **DXT1** (no transparency) or **DXT5** (with transparency). (`RGB24`, `RGBA32`, and `BC7` are also supported, though DXT is recommended.)

![texture](https://github.com/Shell4026/ShellProtector/assets/104874910/872f9d15-7b89-4381-b940-00514bd60638)

### The avatar stays locked after entering the password

1. Make sure **ShellProtectorOSC** is version **1.7 or later**.
2. In VRChat's Action Menu, click **Options → OSC → Reset Config**.
3. If it still doesn't work, delete `C:\Users\<user>\AppData\LocalLow\VRChat\VRChat\OSC` and try again.

### I see my avatar normally, but others still see it locked

- Other players need shader and animation Safety turned off, or **Show Avatar** enabled for you.
- Check that **Key Broadcast** is turned on in your `ShellProtector` Expressions Menu.
- At **sync speed 1**, sync packets can occasionally be missed depending on server or network conditions. Raise the Refresh rate slightly in the OSC program, or switch to **sync speed 2 or higher**.
- Parameter compression assets can conflict with key syncing.
- If none of the above helps, it may be a VRChat parameter sync glitch—try changing your password and re-uploading.

### lilToon: the avatar doesn't look normal in the tester

This is a lilToon editor quirk, and the uploaded avatar is usually fine. Try these in order:

1. Delete your avatar's folder inside `Assets/ShellProtector/Generated` and encrypt again.
2. Restart Unity.
3. Click **Assets → lilToon → Refresh Shaders**. *(This takes a while.)*

### Some parts appear as a single solid color

Encrypt again and restart Unity.

### A texture in another slot was replaced

If your encrypted main texture is also assigned to another material slot, ShellProtector replaces that slot with a fallback texture so the original image does not leak. Assign a separate texture to that slot if needed. *(Rim light and outline textures are an exception and automatically use the decrypted main texture.)*

## License

[MIT](./LICENSE)
