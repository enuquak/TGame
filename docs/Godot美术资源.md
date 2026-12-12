# 河湾小镇 · 美术资源

首批素材用内置 image_gen 生成。原图存放在 [art](../code/client/godot/art/)，随工程提交 Godot 导入配置。三张透明图集采用 3 × 3 排列。garden 第二行从第 400 像素开始，第三行从第 800 像素开始，其余图集每格 418 × 418 像素。替换图集时保持格序，角色朝左时复用右向帧水平翻转。

| 图集 | 第一行 | 第二行 | 第三行 |
| --- | --- | --- | --- |
| fieldkit | 农夫正面、右侧、背面 | 果树、农舍、院门 | 幼苗、萝卜、水塔 |
| village | 守桥人、苔角兽、鱼群 | 芦苇、矿洞、矿石 | 腌菜缸、背包、洒水壶 |
| garden | 池塘、木栅栏、花丛 | 路牌、青荚豆、雏菊 | 立柱、碎石、松树 |

## 生成提示词

### [riverbend.png](../code/client/godot/art/riverbend.png)

```text
Use case: stylized-concept. Asset type: full bleed landscape title screen painting for an original cozy farming RPG. 16:9 extra wide. Draw an idyllic little waterside farming hamlet, in exquisite hand-placed pixel art with real visible chunky square pixels, like an artisan 16-bit game panorama. Wide winding turquoise river with glittering reflections, small wooden footbridge, willow trees, warm red-orange roof of a cream farmhouse with climbing flowers, little lanterns, vegetable patches, wooden fences and a turning wooden water wheel at right center. Tiered jade mountain ridges, billowing pale clouds, sunbeams, a few white birds in the distance. Golden late spring afternoon, bright airy mint sky, teal shade, moss, rich greens, warm apricot highlights and luminous honey light. Main cottage, bridge and storytelling cluster on the RIGHT two thirds; quieter shady foliage, branches and meadow on the far LEFT third behind a future overlay. Detailed foreground flowers on lower edge. Clear silhouettes, gorgeous calm atmospheric perspective. Entire finished scene edge to edge. Absolutely NO writing, no letters, no mockup, no borders, no UI, no logos, no characters.
```

### [meadow.png](../code/client/godot/art/meadow.png)

```text
Use case: stylized-concept. Asset type: one square seamless repeating grass ground TEXTURE for an original top-down pixel farming RPG. A flat orthographic strictly overhead view of a single continuous expanse of lush, lightly sunlit spring pasture, edge-to-edge. Handcrafted 16-bit pixel art with clearly visible large square pixel clusters, limited palette. Medium-light yellow-green moss and apple green turf in organic, low-contrast interlocking patches. Very sparse tiny stylized tufts of two or three grass blades, a few tiny specks of buttery yellow and off-white daisy clusters. Keep it airy, simple, calm and legible under game sprites. Subtle, harmonious colors and light, beautiful green. No structures, no rocks, no paths, no trees, no large plants, no hills, NO shadows or gradients, no perspective, no horizon, no border, no lines, no grid, no UI. Seamless on all four edges.
```

### [fieldkit.png](../code/client/godot/art/fieldkit.png)

```text
Use case: illustration-story. Asset type: one 3 by 3 square transparent sprite atlas of 9 separate game sprites. 1024x1024 square. Natural pixel art for an original cozy farming game seen slightly from above. Each sprite is an isolated cutout centered in its own equal-sized cell, occupying 72% of the width OR height of its cell, clear transparent gutters and margins all around, absolutely no overlap. No shared setting, no ground, no grid lines, no shadows beyond objects, no text of any kind. Delightful premium 32-bit pixel sprites with bold dark forest outlines, crisp large pixels, rich sunlit mint greens and saturated burnt orange, warm highlights, stylized chunky forms.
Top row exactly three sprites left to right: a smiling full body chibi farmer in a wide straw hat with blue overalls and orange bandana facing camera, the SAME farmer in side profile facing right, the SAME farmer as seen from behind.
Middle row left to right: a small round fruit tree with orange fruit and stout trunk, a cute tiny cream cottage with chimney and terracotta gabled roof with a dark green door, an open wooden garden gate covered with white flowering vines.
Bottom row left to right: a single sprout with two bright green leaves, a big plump pink radish halfway out of soil with leaves, a wooden water tank on stilts with a blue roof. All nine objects fully visible with space around them in the exact grid. True transparent alpha background.
```

### [village.png](../code/client/godot/art/village.png)

```text
Use case: illustration-story. Asset type: transparent 3 by 3 sprite atlas, square. Exactly NINE stand-alone inventory-like sprites on a true transparent alpha background, equal-sized cells, uniformly centered on a perfect three by three grid. Fill 70% of each cell's width OR height. At least 15% internal padding on every side, no overlap, no cropping, no lines, no grid, no shadow, no titles. Adorable original cozy farming life RPG, 3/4 overhead pixel sprites. Beautiful 32-bit retro pixel art, dark brown bold outlines, cream highlights, charming proportions, slightly chunky visible pixels, deep teal and warm autumn colors.
Top row left to right: standing elderly white-bearded ferryman in a teal cap and ochre coat with walking stick, tiny round moss monster with sprouting antlers and big gleaming eyes, a silvery jumping fish above a small oval pool with blue ripples and one lily pad.
Middle row left to right: one bunch of tall green marsh reeds with cattails, a small stone arch opening to a dark mine with lanterns, a cluster of copper ore boulders.
Bottom row left to right: lidded maroon earthen pickling crock with red cloth, a rolled-up canvas travel backpack, a small blue watering can with brass spout. Nothing else, no writing or text, nine cleanly separated cutouts.
```

### [garden.png](../code/client/godot/art/garden.png)

```text
Use case: illustration-story. Original pixel art farming game, terrain decoration atlas. Square 3 by 3 sheet of exactly NINE independent sprites, each centered in one equal grid cell and within the central 80 percent of the cell, no overlaps, margin all around and transparent gutters. True transparent alpha background. Top-down 3/4 view cozy 16-bit pixel art, chunky crisp square pixels, clean deep forest outlines, plush rounded silhouettes, spring yellow green and teal, golden light from top left. No text, shadows beyond objects, grid lines, items touching or characters.
Top row left to right: a single small round garden pond of bright turquoise water surrounded by a rim of grassy riverbanks, rocks and lily pads with an open water center; a section of rustic low horizontal two-rail wooden fence with two vertical posts, facing forward; a rounded low spring bush with pink and white flowers.
Middle row left to right: a rustic old wooden directional signpost pointing right with blank unmarked arrow board; a leafy clump of ripe green beans on stalks with visible bean pods; a cluster of three daisies with leaves.
Bottom row left to right: one short weathered wooden fence post, a little cluster of ground pebbles, a tall leafy pine tree. Beautiful isolated terrain props with NO writing, no decorations outside each distinct object.
```

### [slate.png](../code/client/godot/art/slate.png)

```text
Use case: stylized-concept. Asset type: ONE square seamless tileable underground stone floor texture, edge to edge, orthographic view straight down for a 2D pixel art cozy mining RPG. Deep muted navy-grey and slate blue rocks, with occasional subtle cool violet glints and tiny turquoise speckles. Natural broad irregular interlocking flat rock slabs and packed stone gravel in low contrast, a few short hairline cracks and small flat scattered stones. Exquisite hand-placed, crisp, clearly visible medium chunky pixel clusters. Soft even ambient cave lighting everywhere. A quiet calm unobstructed ground layer under characters, no walls, no objects, no icons, no crystals or treasure, no grass or flowers, no perspective, no border, no grid, no glow, no gradient, no shadow, no text. Wrap seamlessly on all four edges.
```
