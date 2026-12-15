# Gameplay CSS essentials

Razor components and CSS remain in the gameplay project. This is an intentionally
small flex-layout subset, not a browser: elements default to flex containers and
relative positioning, and dimensions use Yoga's border-box sizing.

## Screen-space mouse input

Use Blazor event attributes in gameplay Razor components. Callbacks passed into
child components should be `EventCallback` or `EventCallback<MouseEventArgs>`.

Add these imports to the gameplay project's `_Imports.razor` (or the component):

```razor
@using Microsoft.AspNetCore.Components
@using Microsoft.AspNetCore.Components.Web
```

The web import enables Razor's event directives. Without it, Razor can compile
`@onclick` as an inert literal HTML attribute instead of an event binding.

```razor
<button class="action" @onclick="Increment" @onclick:stopPropagation="true">
    <span>Clicks: @_clicks</span>
</button>
@code {
    private int _clicks;
    private void Increment() => _clicks++;
}
```

Supported attributes: `@onclick`, `@onmousedown`, `@onmouseup`, `@onmousemove`,
`@onmouseenter`, and `@onmouseleave`. Click/down/up/move bubble, with
`:stopPropagation` modifiers; enter/leave do not. Only primary-button matched
presses/releases generate clicks. Use `@key` for stable identity in lists.
A disabled button consumes input without invoking callbacks.

Buttons have no implicit appearance. Style them with `:hover`, `:active`, and
`:disabled`. `pointer-events: auto | none` inherits; children can restore `auto`.
Hit-testing uses element boxes, reverse paint order, and nested rectangular clips.
Paint-only changes reuse layout; stationary frames do not rebuild. Noninteractive
HUD regions pass input to gameplay. Only the displayed screen surface handles
input; texture surfaces never do.

Mouse input is queued and drained before gameplay/physics. Each button retains
its original owner until release, even when dragged outside UI. Focus loss,
hidden viewports, target removal, disposal/hot reload, or leaving running Play
cancel captures without clicking. Editor ImGui receives input independently.

Creation, parameter updates, events, and async Razor continuations belong to the
gameplay thread. Async callbacks can await without blocking updates; their renders
publish automatically. Viewport resize requests are deferred to the UI pump.
Custom hosts must call `IInputSystem.ProcessPointerInput` with the registered
`IPointerInputRouter` every update, even when interaction is disabled, and supply
viewport origin/size in window logical points. The editor and standalone runtime
already do this, including DPI conversion.

Double-click, context menus, clipboard and world-space picking remain deferred.

## Keyboard focus

Keys and typed text reach gameplay UI through the same queue as the mouse. The
UI only takes the keyboard while one of its elements has focus; otherwise every
key goes to gameplay. Only the displayed screen surface takes keys.

Focusable elements are buttons, text `<input>`s and elements with a `tabindex`.
`tabindex="-1"` is focusable by click and code but skipped by Tab. Focus moves by:

- Tab and Shift+Tab, in document order, wrapping around;
- the arrow keys (except in a text field), to the nearest element in that direction;
- a click on a text field or an element with a `tabindex`. A click on a plain button
  does not take focus, so a clicked HUD button never keeps Space or Enter from gameplay;
- `autofocus`, the first time an element with it renders while nothing has focus.
  Give a menu's first button `autofocus` to make it keyboard-driven when it opens;
- `IGameplayUiSurface.FocusElement(id)` and `ClearFocus()`, from gameplay code.

Keyboard and code focus scroll the element into view in its scroll containers.
Style it with `:focus`. Enter and Space click the focused element (Enter on a text
field fires `onchange` instead). Escape drops focus, which returns the keyboard to
gameplay. `@onfocus` and `@onblur` fire on the element; `@onkeydown` and `@onkeyup`
fire on it and bubble, with the DOM `Key` and `Code`.

While something has focus, gameplay does not see Tab, Enter, Space, Escape or the
arrow keys, nor any key in a text field. Other keys still reach gameplay, unless a
handler on the focused path declares `@onkeydown:preventDefault`, which also
cancels the default action (for example Tab navigation). A key keeps its owner from
press to release. `IGameplayUiSurface.HasKeyboardFocus` tells gameplay whether the
UI has the keyboard. Directional moves and activation are input-agnostic, so
gamepad navigation can drive the same model.

## Text fields

```razor
<input class="name" placeholder="Character name" maxlength="24"
       @bind="_name" @bind:event="oninput" @onchange="Commit" />
```

`<input>` with no `type`, or `text`, `search`, `email`, `url`, `tel`, `number` or
`password`, is a single-line text field. It keeps its own value while it is edited,
like a browser's DOM value; a render with a different `value` replaces it. It fires
`oninput` after every edit and `onchange` on Enter or when focus leaves with a
changed value, both with `ChangeEventArgs`, so `@bind` and `@bind:event="oninput"`
work. `placeholder`, `maxlength`, `readonly`, `disabled` and `type="password"` are
supported.

Typing uses committed text from the platform, so IME compositions arrive whole.
Backspace, Delete, the arrows, Home and End move over whole text elements (an emoji
or accented letter is one step). Shift extends the selection, Option/Alt or Control
moves by word, Command moves to the ends, and Command/Control+A selects all. Held
editing and navigation keys repeat on the UI's own timer. A click places the caret and
a drag selects. Clipboard, undo and multi-line `<textarea>` are not supported.

A field is a row flex container that clips its text and scrolls it to keep the caret
in view. Its default size is `width: 12em; min-height: 1.4em`. `caret-color` sets the
caret; the selection is drawn in the caret colour at 35% opacity. The placeholder is
drawn at half opacity.

## Scrolling

`overflow: auto | scroll`, or `overflow-x`/`overflow-y`, makes an element a scroll
container that clips like `hidden`. Its content scrolls by mouse wheel (Shift turns
vertical wheel into horizontal), by dragging the content or the scrollbar thumb, and
by keyboard focus. Any scroll container under the pointer keeps the wheel from
gameplay, even at its end; the innermost one that can still move takes it.
A drag that moves more than 6 points scrolls, and the press no longer clicks.
`@onwheel` fires first, and `@onwheel:preventDefault` stops the scroll.

Scrolling never re-runs Razor or Yoga: only geometry is rebuilt, and hit testing
follows the scrolled content. The scroll range comes from the container's direct
children; content that overflows to the left or top is not reachable, as in CSS.
Children of a scroll container do not shrink along its scroll axis.

`scrollbar-width: auto | thin | none` and `scrollbar-color: <thumb> <track>` style
the scrollbar, drawn over the content's edge while it overflows.

## Nine-slice images

`border-image` draws a texture cut into corners, edges and a centre over the
element's box, above its background. There are no CSS borders, so it is drawn
over the border box and does not change layout.

```css
.panel {
    border-image: url("/Assets/UI/Panel.png") 24 fill / 12px round;
}
```

- `border-image-source`: `url(...)` or `none`, packed like `background-image`.
- `border-image-slice`: 1–4 unitless texture pixels or percentages, plus `fill`
  to draw the centre (CSS leaves it empty without `fill`).
- `border-image-width`: 1–4 lengths, or `auto`, the slice in CSS pixels. Sides that
  would overlap are all scaled down together.
- `border-image-repeat`: `stretch`, `repeat` (centred, with cut ends) or `round`
  (whole tiles), one value or one per axis.

The shorthand accepts `<source> <slice> [fill] [/ <width>] [<repeat>]`. An outset
other than 0 and `space` are not supported.

## Weight, slant and letter spacing

A font has one face, so `font-weight` and `font-style` are synthesized from it, as
browsers do for a family without bold or italic faces. All three properties inherit.

- `font-weight: normal | bold | <1–1000>`: 600 and above thickens every glyph's
  outline by 0.022 em, which roughly doubles the stems of a book weight at UI sizes,
  like TextMesh Pro's bold. It does not change the advance; add `letter-spacing` for
  that.
- `font-style: normal | italic | oblique [<angle>]`: shears glyphs around the
  baseline. `italic` and `oblique` lean 14°, and an angle between -90deg and 90deg
  sets its own. Shearing does not change layout.
- `letter-spacing: normal | <length>`: added after every character, and measured by
  layout. `em` is the element's font size; the computed length inherits.

```css
.column-header { font-weight: bold; letter-spacing: 0.07em; }
.flavour-text { font-style: oblique 19.3deg; }
```

## Underlines

`text-decoration: underline` draws a line under each line of an element's text, as
wide as the line's characters, as TextMesh Pro's underline style does.
`text-underline-offset: <length>` sets how far below the baseline its top is (0.1 em
when `auto`), and `text-decoration-thickness: <length>` how thick it is (0.05 em, at
least a pixel, when `auto`). All three inherit.

```css
.quest-title { text-decoration: underline; text-underline-offset: 6.7px; text-decoration-thickness: 1.6px; }
```

## Revealing text

`-wolf-visible-characters: all | <count>` draws only the first `<count>` characters of
an element's text, as TextMesh Pro's `maxVisibleCharacters` does. The whole text is
still laid out, so a typewriter effect never rewraps a line as a word grows. Spaces
count as characters. It inherits, so set it on the element that holds the text; it
changes only what is drawn, never layout.

```razor
<div class="line" style="-wolf-visible-characters: @Revealed">@Line</div>
```

## Image tint

`-wolf-image-tint: <color>` multiplies the element's `background-image`, `border-image`
and `<img>` by a colour, so one white texture can be drawn in several colours, as a
Unity UI image's colour does. It is not inherited and does not affect text or the
background colour. White, the default, leaves images as they are.

```css
.health-fill {
    border-image: url("/Assets/UI/BarInWhite.png") 0 13 fill / 0 6.5px;
    -wolf-image-tint: #e03f34;
}
```

## Masks and clipping

`overflow: hidden` with `border-radius` clips children to the rounded box, and a
background image or `<img>` is cut to the element's own rounded corners.
`border-radius` accepts pixels or a percentage of the box's smaller side, so
`border-radius: 50%` with `overflow: hidden` makes a circular mask for a minimap or
portrait. Rounded clips nest and intersect, and hit testing respects them. Clipping
happens on the CPU (convex polygon clipping with interpolated texture coordinates),
so it works on every backend. Image masks such as `mask-image` are not supported.

## Opacity and fades

`opacity` applies to an element and everything inside it. Children are multiplied
per primitive rather than composited as one layer, so overlapping children of a
half-transparent group show through each other.

`transition: opacity <duration> [<easing>] [<delay>]` (or `all`) animates opacity
changes on real time, so fades keep going while the game is paused or slowed:
`linear`, `ease`, `ease-in`, `ease-out` and `ease-in-out`, in `s` or `ms`. An
element does not animate when it first appears, as in a browser: keep it rendered
and toggle a class to fade it in or out. A transition only rebuilds geometry. An
element at opacity 0 still takes the pointer unless it sets `pointer-events: none`.

## Transforms

`transform` moves, scales and turns an element and everything inside it after
layout, so its siblings keep their places. Functions are `translate(x[, y])`,
`translateX`, `translateY`, `scale(x[, y])`, `scaleX`, `scaleY` and `rotate(angle)`,
applied right to left as in CSS. Translations take lengths or percentages of the
element's own box, so this centres an element on a point regardless of its size:

```css
.prompt {
    position: absolute;
    left: 50%;
    top: 58%;
    transform: translate(-50%, -50%);
}
```

Scales take numbers or percentages, and a negative scale mirrors. Angles take
`deg`, `rad`, `grad` or `turn`. `transform-origin` takes the same keywords,
percentages and lengths as `background-position` and defaults to the centre.

Transforms nest. Drawing, clipping and hit testing follow them: a turned
`overflow: hidden` element clips its children to its turned box, and pointer
`offsetX`/`offsetY` are in the element's own untransformed space. A scale of 0
hides the element and makes it unhittable. 3D functions, `skew`, `matrix` and
transitions of `transform` are not supported.

## World-anchored elements

Health bars and markers can follow world points without rendering Razor or running
layout every frame:

```razor
@foreach (var enemy in Enemies)
{
    <div class="health" data-world-anchor="@enemy.Key" @key="enemy.Key">...</div>
}
```

```css
.health { position: absolute; left: -40px; top: -60px; width: 80px; }
```

```csharp
surface.SetWorldAnchor(enemy.Key, enemyPosition);
surface.SetWorldAnchor("quest", questPosition, new UiWorldAnchorOptions(ClampToScreen: true, ScreenMargin: 32));
uiHost.SetWorldViewFromCamera(world);   // once per frame, after cameras and anchors moved
```

The anchor's projected point, in logical pixels, is added to the element's laid-out
position, so an absolutely positioned element under the root with `left`/`top`
offsets sits relative to the point. An element is hidden while its anchor is unset,
there is no camera, or its point is behind the camera. With `ClampToScreen` it is
pinned to the screen edge in the point's direction instead, as quest markers are.
`SetWorldView` repaints at once, so anchors do not lag a frame behind the camera.
`SetWorldViewFromCamera` uses the world's first enabled camera, as the renderer
does. Only screen surfaces project anchors. A compass strip needs no world
projection: position its markers by bearing in Razor, or anchor them with
`ClampToScreen`.

```css
:root { font-size: 20px; }
.hud {
    position: absolute;
    right: 2rem;
    bottom: 24px;
    width: 300px;
    padding: 12px 20px 16px;
    padding-left: 1em;
    font-size: 90%;
    overflow: hidden;
}
.centered { width: 200px; margin: 0 auto; }
.fill { position: absolute; inset: 10px 20px; }
```

## Reference resolution

A screen surface normally lays out in the window's logical pixels. Set
`UiSurfaceOptions.ReferenceHeight` to author it at a fixed height instead: CSS
pixels scale so that the viewport is always that many pixels tall, and the width
follows its aspect ratio. A menu designed at 1920×1080 with `ReferenceHeight = 1080`
lays out at exactly those pixel values on a 16:9 screen of any size, like Unity's
canvas scaler set to scale with screen size and match height. Pointer coordinates
are in the same CSS pixels. `ReferenceWidth` does the same for the width, like a
canvas scaler that matches width, and lets the height follow the aspect ratio.

## Spacing and units

`padding` and `margin` support the standard 1–4-value order: all sides;
vertical/horizontal; top/horizontal/bottom; top/right/bottom/left. Each has
`-top`, `-right`, `-bottom` and `-left` longhands. Declaration order and selector
specificity apply normally; a later shorthand replaces all four sides.

Supported lengths are `px`, `%`, `em`, `rem`, `vw`, `vh`, and unitless pixels for
compatibility with the initial engine subset. Padding is nonnegative; margins
can be negative or `auto`. Percentage padding and margins, including vertical
sides, are resolved against the containing width by Yoga. Auto margins consume
available flex space; they do not create browser block-layout margin collapsing.

`font-size` inherits by default and supports these units plus `inherit`. Its `em`
and `%` values reference the parent's font size; its `rem` references the UI root.
Set that root with `:root`; its initial font size is 16 logical pixels. In spacing,
dimensions and offsets, `em` references the element's final computed font size,
regardless of declaration order. Viewport font sizes recompute when resized.

## Anchoring and clipping

`text-align: left | center | right` is inherited and aligns each explicit or wrapped
line within the text node's content width. `inherit` is supported; alignment does
not change text measurement or trigger Yoga layout. Flex alignment still positions
the text box independently. Whitespace/newline handling is unchanged for now.

`left`, `top`, `right`, `bottom` and the 1–4-value `inset` shorthand accept lengths
or `auto`. Use `position: absolute` for corner anchors. Opposing insets stretch
auto-sized elements. Yoga's relative containers provide the containing blocks.

`overflow: visible` is the default. `overflow: hidden` clips descendants to the
element's rectangular padding box (there are currently no borders). Nested clips
intersect and restore correctly for siblings. Both screen and render-to-texture
surfaces use the same physical-pixel scissors, including HiDPI scaling. Fully
clipped quads are skipped, and adjacent geometry with identical clip/material
state stays batched. See Scrolling and Masks and clipping below for scroll
containers and rounded clips, and Transforms for transformed clips.

## Images

`<img>` and `background-image` draw texture assets. Reference a texture either way:

```razor
<img src="/Assets/UI/Potion.png" />   @* a project texture source path *@
<img src="@item.Icon" />              @* an AssetRef<Texture> *@
```

```css
.panel {
    background-image: url("/Assets/UI/Panel.png");
    background-size: cover;
    background-position: center;
    background-repeat: no-repeat;
}
```

A build packs every texture whose path appears whole in the gameplay assembly
(including Razor markup) or in a CSS `url()`. A path assembled at run time, such as
`$"/Assets/Icons/{name}.png"`, is only packed if that exact path also appears
somewhere as a literal; prefer an `AssetRef<Texture>` on the data instead. An
`AssetRef` arrives as `asset:<node id>`, because Blazor turns every HTML attribute
value into a string, and is packed through the data that references it. A CSS
`url()` that names no texture fails the build.

An `<img>` takes its texture's size in CSS pixels. Set one side and the other
follows the aspect ratio; set both and it stretches (`object-fit: fill`).

Backgrounds follow the browser's initial values: `background-size: auto`,
`background-position: 0% 0%` and `background-repeat: repeat`. Supported values are
`background-size: auto | cover | contain | <length-or-%> [<length-or-%>]`,
one- or two-value `background-position` keywords, percentages and lengths, and
`background-repeat: repeat | no-repeat | repeat-x | repeat-y`. The background is
drawn over the background colour and under the children. The `background`
shorthand, `round`/`space`, edge offsets such as `right 10px` and gradients are
not supported.

## Diagnostics

Unsupported properties and unsupported/invalid values emit a warning once per
distinct declaration per stylesheet. They are ignored rather than overriding
earlier valid declarations. This includes inline styles and unimplemented
`@font-face` descriptors. The parser is still a subset; functions such as `calc()`
and `var()`, `!important`, general at-rules and browser typography/layout keywords
are not supported.

Format numbers embedded in CSS with invariant culture, e.g.
`value.ToString(CultureInfo.InvariantCulture)`: CSS requires a decimal point, even
when the gameplay/editor locale uses commas.
