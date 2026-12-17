# VRoid Plus

An unofficial plugin for the **Steam version of VRoid Studio** (1.26.1 or newer) that adds:

| Feature | Where |
|---|---|
| **Custom face sets**: save every face selection and slider under a name and load it onto any model, like the built-in face sets | *Face Sets* tab |
| **Hair merge**: add the hair groups of any hairstyle (built-in or custom; Front, Back, Overall Hair, Extensions, Side, Ahoge, Extra) to the hairstyle you're editing, keeping its own groups | *Hair Merge* tab |
| **Hair anchor bones**: make a hair group follow any bone on the model instead of the head | *Hair Anchors* tab |
| **Extra body sliders**: Bicep, Forearm, Thigh and Calf size, plus 20 more under *More sliders* (head, neck, torso, arms, hands, fingers, legs, feet, overall). Saved per `.vroid` file | *Body* tab |
| **Accessory anchor bones**: same as hair anchors, for accessories | *Accessories* tab |
| **Expanded pose editor**: *Show Controller* starts off, and you can load **.fbx** poses and animations (play/pause, like built-in animations) | *Pose* tab |

> VRoid Plus is a fan-made mod. It isn't made or supported by pixiv/VRoid. Back up your `.vroid` files before using it.

---

## Install (one double-click)

1. Download this project: green **Code** button → **Download ZIP**. Extract the ZIP anywhere (for example your Desktop).
2. Make sure VRoid Studio is **closed**.
3. Double-click **`Install-VRoidPlus.bat`**.

The installer does everything else:

- Finds VRoid Studio in your Steam library. If it can't, it asks you for the folder.
- Installs [BepInEx 6](https://github.com/BepInEx/BepInEx), the mod loader.
- Starts VRoid Studio **once** so BepInEx can prepare itself. This takes 1–5 minutes, and VRoid closes on its own.
- Downloads a private copy of the .NET build tools (about 200 MB, only the first time; no admin rights needed).
- Builds VRoid Plus for *your* exact VRoid version and puts it in place.

- Starts VRoid Studio and checks that VRoid Plus loaded, then tells you whether it worked.

After that, start VRoid Studio from Steam as usual. To open VRoid Plus, click **VRoid+** in the bottom-left corner or press **Ctrl+Shift+V**. You can change the shortcut in the *Setup* tab.

**After a VRoid Studio update**, if VRoid Plus stops working, run `Install-VRoidPlus.bat` again.

**If something goes wrong**, the installer says so and keeps its window open. Send `%LOCALAPPDATA%\VRoidPlus\install-log.txt` and `%LOCALAPPDATA%\VRoidPlus\BepInEx-LogOutput.log`; you can paste these paths into the File Explorer address bar.

**To uninstall**, run `Uninstall-VRoidPlus.bat`. It removes the plugin, and optionally BepInEx too. Your saved face sets and hair library are backed up to `Documents\VRoidPlus-backup`.

> Windows SmartScreen may warn about the `.bat` file because it was downloaded. Click **More info → Run anyway**.
> Some antivirus tools flag BepInEx's `winhttp.dll`. This is a known false positive for mod loaders.

---

## Using the features

### Face Sets
Type a name and press **Save current face** while editing a model. Press **Load** next to a saved set to apply it to the current model. Files are stored in `VRoid Studio\BepInEx\config\VRoidPlus\FaceSets\`, so you can share them.

### Hair Merge
1. In VRoid's hairstyle editor, open the hairstyle you want to take hair groups **from**. This can be any built-in or custom hairstyle in any slot. In VRoid Plus, give it a name and press **Copy to library**.
2. Open the hairstyle you want to add them **to** and press **Add to this hairstyle** on the library entry.

The edited hairstyle keeps all its own groups and gains the imported ones. You can repeat this as often as you like, with as many hairstyles as you like.

### Hair Anchors / Accessories
Each hair group (as VRoid's hair editor lists them, with or without physics) or accessory is listed with the bone it currently follows. Press **Choose bone…** and pick any bone. The list shows the main skeleton by default; untick *Main skeleton bones only* to see every bone. **Reset** puts it back on its original bone. VRoid rebuilds parts whenever you edit them, and VRoid Plus re-applies your choice automatically.

If a part is missing from the list, tick **Show every mesh**.

### Body
Bicep, Forearm, Thigh and Calf size are always shown. Press **More sliders...** for 20 more, grouped as:

- **Head & neck:** Head Size, Neck Thickness
- **Torso:** Shoulder, Upper Chest, Chest, Waist, Hip, Hip Width, Butt, Whole Torso Thickness
- **Arms & hands:** Whole Arm Thickness, Hand Size, Hand Thickness, Finger Thickness, Thumb Thickness
- **Legs & feet:** Whole Leg Thickness, Foot Size, Foot Width, Toe Size
- **Overall:** Overall Thickness

Every slider goes from 50% to 200%, and sliders acting on the same body part combine. Thickness sliders reshape the mesh around each bone; Size sliders scale the whole part evenly (fingers and toes included). Clothes follow, and the changes show in photo mode and in exports.

**Thigh squish (sock line)** slims each leg below a line you set, like the band of a thigh-high sock pressing in; nothing above the line gets bigger. Per leg: *Line height* (0% hip to 100% knee), *Depth*, *Edge softness* (crisp to rounded) and *Fade back* (on by default: the slimming eases out again over the *Fade length*; off: the leg stays slimmer all the way down). *Copy to other leg* mirrors the settings.

**Bulges (stomach, groin)** add a smooth rounded bulge to the front of the body, with Amount, Width, Height, Position (up/down) and, for the stomach, Roundness. Tight clothing on the body follows it.

**Seam squish (underwear, shorts)**: tick tight clothing items; they keep their size while the skin just outside their edges bulges a little and fades back to normal (*Amount*, *Width*). The outline comes from the item's texture transparency; clothing painted onto the body texture isn't supported.

Slider values and anchor choices belong to the open `.vroid` file. They're kept while you edit and stored only when you save the file in VRoid (Save or Save As). Opening another file loads its own settings; a new model starts with none. They're stored in `BepInEx\config\VRoidPlus\models\`, not inside the `.vroid` itself, so they stay on this PC.

**Round / inflate nose tip** (Body tab, *Nose*): VRoid's noses come to a point. *Round nose tip* gives the tip a rounder, softer cap; *Inflate nose tip* swells it into a ball; both at 100% make a nearly spherical tip (0% = VRoid's own); both go up to 300% for exaggerated noses. The tip is one fixed vertex of VRoid's face mesh, since the face's topology never changes. The first time a face layout is seen, that vertex is taken once as the most forward centre-line vertex between VRoid's nose helper bones. Its number is then saved to `BepInEx/config/VRoidPlus/nose-tips.txt` and used from then on, whatever the nose's shape. The Body tab and the diagnostics show the tip's vertex number and how many vertices moved. The bridge, nostrils and lips stay. Applies in the editor, photo mode and exports; saved with the `.vroid` file.

**Keep the toes under socks and bodysuits** (Body tab, *Feet*): VRoid swaps the foot for a toeless sock shape whenever it thinks socks are worn, including full-body suits. With this on, the real foot with toes is put back. The plugin keeps a copy of the foot from the last time VRoid showed the toes on this model (stored in the plugin's data folder), bound to the model's own foot bones; if there's no copy yet, take the item off once and put it back. Foot Size and the other body sliders still apply. If you change the foot in VRoid while the item is on, take the item off once to update the copy.

### Physics
Makes hair, skirts and dresses, bust and other swaying parts flowier or springier: Stiffness (lower = flowier), Damping (lower = bouncier) and Gravity per category, as a percentage of VRoid's own settings. These settings affect photo mode, where VRoid runs the physics. Saved with the `.vroid` file.

**Add physics to clothing** (Physics tab): set a clothing item's type to *Skirt / dress* (a ring of physics chains: more, softer bones than VRoid's), *Shirt hem* (a ring of chains from the hem up to the *Reach* you set, e.g. mid-chest) or *Tie / hanging item* (one chain). Choose chains around, joints per chain and reach. The moving part of the item is re-weighted to the new bones and driven like VRoid's skirt physics, with VRoid's collisions. Works in photo mode and is included in exported VRMs and VRoid Hub uploads; saved with the `.vroid` file.

**Fitted body collisions** (Physics tab): replaces VRoid's rough body colliders with spheres fitted to the body's actual shape, including the body sliders and thigh squish. Each sphere is centred in the body's cross-section, sized to the nearest point of the skin (so none stick out of the body), and placed in its bone's own frame, so it follows the body in any pose. Exports are fitted to the exported body itself; VRoid's old colliders on those bones are removed from the file when nothing uses them any more. Skirts, dresses and coats get the hips and legs; ties, shirt hems and accessories get the torso and thighs; hair gets the neck, back, shoulders and arms. VRoid's head and hand colliders stay. The bust and the jiggle bones never get collisions. Each category can be switched off. *Fit* makes the spheres bigger or smaller (80–130%; 100% = flush with the skin), and *Detail* (Low / Normal / High) sets how many spheres are used. Used in photo mode and written into exports and VRoid Hub uploads; saved with the `.vroid` file.

**Butt & thigh jiggle** (Physics tab, off by default), each with its own *Amount* slider (50–200%):

- **Butt:** one physics bone per cheek, each holding the skin of its cheek from the top of the thigh up to the navel line, on a stiff, damped spring with no gravity and no collisions. Each cheek's spring hangs on its own thigh, so leg swings as well as body movement set it jiggling, but the cheek itself stays on the pelvis and only copies the spring's wobble, so it never swings along with the leg. Its weights fade out gradually over the surrounding skin (spread over the mesh's neighbouring vertices, so there's no hard line where the jiggle stops). The bone reaches from deep inside the pelvis to the cheek, aimed along the skin's average outward direction, so the skin slides along the surface as it moves and keeps its volume. *Butt amount* sets how much skin it holds and how stiff it is.
- **Thighs:** twist only. Each thigh gets a bone along its own axis that turns slightly around the thigh's length when the leg moves, at most 10° either way; it never bends or warps the leg. A hidden spring sticking out sideways drives it, and the bone copies only that spring's turn around the thigh. *Thigh amount* sets how loose the spring is and how much of its turn is copied.

Clothing over the buttocks and thighs (skirts, shorts, tights, pants) moves with the jiggle so it doesn't clip: the closer it sits to the skin, the more it follows. Works in photo mode and is included in exported VRMs and VRoid Hub uploads; saved with the `.vroid` file. In VRM 1.0 exports the springs are on the hidden drivers and the skin bones follow them through `VRMC_node_constraint` constraints (rotation for the butt, roll for the thigh twist; the twist is limited by the constraint's weight rather than a hard 10° cap). VRM 0.x has no constraints, so there each cheek is a plain spring on the pelvis (body movement only, not the legs) and the thighs don't twist.

### Materials

Per-material adjustments: pick a material from the list (for the selected model in photo mode, or the editor's model) (items whose parts all share one material name in VRoid, such as a one-piece's four textured parts, are listed once per part, "part 1 of 4" and so on, with the part's texture name), then set:

- **Opacity**: makes it see-through (0% = invisible).
- **Glow**: the material glows in its own colours, tinted by a colour you pick.
- **Metallic shine**: a reflective, metal-like sheen (a matcap) tinted by a colour you pick.
- **Rim light**: a coloured glow around the edges.

Opacity, Glow and Shine can each have a **mask**: a PNG laid out like the material's texture (same UVs; any size). White = full effect, black = none, and transparent pixels count as black. Changes show in photo mode and are written into exported VRMs and VRoid Hub uploads; they're saved with the `.vroid` file (masks are copied into the plugin's data folder). On export, parts sharing a name are numbered `_01`, `_02`, ... (the way VRoid numbers them in the file anyway), in the same order as the list, so each part keeps its own changes. Settings saved before 0.1.46 that covered every part at once still apply to each part until you change one. The editor view uses VRoid's own shaders and doesn't change. Limits: a masked opacity only shows in exports; VRM 0.x exports can't mask the shine; the shine mask also masks the rim light (VRM 1.0 uses one texture for both); if VRoid's material reduction (texture atlas) is on during export, materials get merged and renamed, so the changes can't find them.

### Pose
- **Show Controller** is switched off each time the pose editor opens. You can turn it on again as usual. You can disable this behaviour in the Pose tab.
- **Load .fbx file…** loads a pose or animation from a binary FBX (Mixamo, Blender, Maya, etc.). Animations play like VRoid's built-in ones: you get Play/Pause (and a choice of animation if the file has several), and the pose isn't editable while it's loaded. Press **Unload** to go back to normal posing.
  **Mirror pose** swaps left and right.
  Tick **Let photo mode control the head** to keep the body on the animation while the head follows photo mode (for example looking at the camera). With it ticked, pausing an animation (or loading a still pose) keeps VRoid's controller available, so you can pose the head with it while the body holds the pose. **Let photo mode control the fingers** does the same for the fingers (the hands themselves keep the animation), so photo mode hand poses apply.
  Bones are matched by name: Mixamo, VRoid/VRM, Unity-style, 3ds Max Biped and most common rigs work. Text (ASCII) FBX files aren't supported; re-export them as binary.

---

### Clothing shape keys (Setup tab)

VRoid's clothing meshes have shape keys (sleeve length, skirt flare and so on), but VRoid merges the clothing when it exports and keeps only the shape they're set to.

- **Scan clothing shape keys** writes every clothing mesh's shape keys to `BepInEx/config/VRoidPlus/shapekeys/<model>-shapekeys-<time>.json`. For each mesh it lists the vertex positions as exported, and for each key its name, current value and each moved vertex's offset (sparse, per frame). Coordinates are metres in the model's root space with Unity's axes, so another tool can find the same vertices in an exported `.vrm` by position. In a VRM 1.0 file that's (-x, y, z).
- **Keep clothing shape keys in exports and uploads**: before VRoid writes the file, each merged export mesh gets the shape keys of the clothing its vertices came from (matched by position), so the `.vrm` has them as blend shapes (glTF morph targets). At 0 the model looks as exported; turning a key up moves the clothing from there. A name used by more than one clothing item gets the item's mesh name in front. After each export, the Setup tab and the diagnostics say how many of the keys actually made it into the file, in case VRoid's exporter drops some.

### Upload check (Setup tab)

VRoid 2.17 uploads to VRoid Hub from its own screen, which shows photo mode inside it. While that screen is open, the plugin's clothing physics, jiggle and fitted collisions stay off VRoid's model, as on the export screen. The uploaded file still gets them unless pass-through is on.

If an export or a VRoid Hub upload fails, try it once more and then press **Save diagnostics**. The ZIP's `status.txt` has an *Upload check* section:
- every export/upload step VRoid took and what the plugin changed at each one;
- VRoid Hub's reply when a request fails (HTTP status and the server's own error message);
- a check of the exact file VRoid sent: GLB structure, buffers, bone tree, duplicate bone names, springs, colliders and constraints, plus a list of what the plugin added.

VRoid's own error message, if it shows one, is recorded word for word. The file itself is included as `last-upload.vrm`. **Leave exports and uploads untouched** makes the plugin keep out of exports and uploads entirely (no body shape, physics, collisions or material changes), for a quick test of whether the plugin is involved at all.

## Mapping (Face Sets and Hair Merge)

Body sliders, anchors and FBX poses only use Unity's standard objects, so they work on any VRoid version.

**Face Sets** and **Hair Merge** have to read and write VRoid's own internal data (the face settings object and the list of hair groups). VRoid's internal names aren't public and can change between versions. The plugin therefore reads their location from `BepInEx\config\VRoidPlus\mapping.json`. Until that's filled in, these two tabs say *"isn't connected for this VRoid version yet"*.

The **Setup** tab has the tools to fill it in:

1. **Search singletons** for a keyword (`Face`, `Hair`, `Avatar`, `Editor`, …) and press **Explore** on a result.
2. Click **›** to walk into objects until you reach the face settings object, or the list of hair groups of the open hairstyle.
3. Press **Use as Face data** or **Use as Hair group list**.
4. Optionally, set a *refresh* method (a path ending in `()`) that VRoid Plus calls after applying changes, so VRoid redraws the model.

Once a working `mapping.json` exists for a VRoid version, it can be shared, and it's meant to ship with the plugin. **Write type dump** saves a list of VRoid's internal types to `type-dump.txt`, which helps whoever creates the mapping.

Path syntax: `Namespace.Type::StaticMember.Member.List[0].Method()`, or `$find:Namespace.ComponentType::Member` to start from a live component in the scene.

---

## Known limitations

- **Exporting (VRM) and saving (.vroid)**: anchor bones, body sliders and FBX poses act on the model in VRoid's 3D view. Whether VRoid's exporter keeps them depends on how it rebuilds the model at export time, and that hasn't been verified yet. Check your exported model. Face sets and imported hair groups are written into VRoid's own data, so they save and export normally.
- Body slider values and anchor choices are stored in VRoid Plus's settings (`BepInEx\config\VRoidPlus\`), not inside the `.vroid` file. They apply to whichever model is open.
- Hair vertices that VRoid skins directly to the head bone (not to the hair's own bones) stay on the head.
- The window is drawn with basic Unity drawing calls only, because VRoid's Unity build lacks most of the usual UI toolkit (GUILayout). If a control isn't available it switches to a simpler version and notes it in `BepInEx\LogOutput.log`.

---

## For developers

```
src/VRoidPlus/
  Plugin.cs                 BepInEx entry point + the injected MonoBehaviour
  Core/Compat.cs            everything IL2CPP-specific lives here
  Core/Avatar.cs            finds the edited avatar and its bones
  Core/ReflectionPath.cs    resolves mapping.json paths
  Core/ObjectSnapshot.cs    generic object <-> JSON (face sets, hair groups)
  Core/Explorer.cs          type dump + object browser for the Setup tab
  Features/                 one class per feature
  Fbx/                      binary FBX reader, scene evaluation, humanoid retargeting
  UI/                       IMGUI window, Windows file dialog
installer/                  PowerShell installer / uninstaller
```

- **Real build** (what the installer runs): `dotnet build src/VRoidPlus/VRoidPlus.csproj -c Release -p:GameDir="C:\...\VRoid Studio"`. This compiles against the interop assemblies BepInEx generated in `BepInEx\interop`, and defines `IL2CPP`.
- **Check build** (no game needed): `dotnet build src/VRoidPlus/VRoidPlus.csproj`. This compiles against public Unity 2022.3 reference assemblies to catch errors. The output isn't a working plugin.
- If a `prebuilt/VRoidPlus.dll` exists, the installer uses it when building fails.
