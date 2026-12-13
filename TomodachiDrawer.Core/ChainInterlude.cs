using SkiaSharp;
using TomodachiDrawer.Core.Models;
using TomodachiDrawer.Core.OutputSinks;

namespace TomodachiDrawer.Core
{
    /// <summary>
    /// The kind of thing being created in the Palette House. Picked on the
    /// type-selection screen when a new drawing is started (see ChainInterlude).
    /// The type decides the canvas size and where the cursor starts, since every
    /// fresh canvas starts with the cursor centered, not in a corner.
    /// </summary>
    public enum CreationType
    {
        Anything,
        Books,
        Music,
        Videos,
        VideoGames,
        Pets,
    }

    /// <summary>Canvas geometry for one <see cref="CreationType"/>.</summary>
    /// <param name="Width">Canvas width in pixels.</param>
    /// <param name="Height">Canvas height in pixels.</param>
    /// <param name="CenterOffsetX">
    /// D-pad presses from the centered starting cursor to the left edge
    /// (i.e. the cursor's X in canvas coordinates when a fresh canvas opens).
    /// </param>
    /// <param name="CenterOffsetY">
    /// D-pad presses from the centered starting cursor to the top edge
    /// (i.e. the cursor's Y in canvas coordinates when a fresh canvas opens).
    /// </param>
    public sealed record CanvasSpec(int Width, int Height, int CenterOffsetX, int CenterOffsetY);

    /// <summary>
    /// Per-type canvas table. Source of truth is chain-plan.md §5 (Bray's
    /// measurements, Dec 12 2026). The center offsets are the fresh canvas
    /// cursor position (reference only, used in log lines): since Dec 13
    /// 2026 drawings home to (0,0) instead of routing from the center, a
    /// shifted drawing is no longer fixed by correcting this table.
    /// </summary>
    public static class CreationTypeInfo
    {
        public static CanvasSpec GetSpec(CreationType type) =>
            type switch
            {
                CreationType.Anything => new CanvasSpec(256, 256, 129, 129),
                // 180 wide: 180/2 + 1 = 91. Height is the full 256.
                CreationType.Books => new CanvasSpec(180, 256, 91, 129),
                CreationType.Music => new CanvasSpec(256, 256, 129, 129),
                // Odd height (131): 131/2 + 1 = 66.5, so 66 or 67 — verify on hardware.
                CreationType.Videos => new CanvasSpec(256, 131, 129, 66),
                CreationType.VideoGames => new CanvasSpec(256, 144, 129, 73),
                CreationType.Pets => new CanvasSpec(256, 256, 129, 129),
                _ => new CanvasSpec(256, 256, 129, 129),
            };

        public static string DisplayName(CreationType type) =>
            type switch
            {
                CreationType.Anything => "Anything",
                CreationType.Books => "Books",
                CreationType.Music => "Music",
                CreationType.Videos => "Videos",
                CreationType.VideoGames => "Video Games",
                CreationType.Pets => "Pets",
                _ => type.ToString(),
            };

        /// <summary>Position on the 2x3 type-selection grid (row, col), top-left is (0, 0).</summary>
        public static (int Row, int Col) GridPosition(CreationType type) =>
            type switch
            {
                CreationType.Anything => (0, 0),
                CreationType.Books => (0, 1),
                CreationType.Music => (0, 2),
                CreationType.Videos => (1, 0),
                CreationType.VideoGames => (1, 1),
                CreationType.Pets => (1, 2),
                _ => (0, 0),
            };
    }

    /// <summary>
    /// The on-screen keyboard on the "What kind of thing is this?" name-entry
    /// screen, mapped from Bray's photo (Dec 12 2026). It is a QWERTY grid;
    /// the cursor starts on '1' (row 0, col 0) and STAYS on the last typed
    /// key after pressing A. D-pad moves one key at a time and is assumed not
    /// to wrap at the edges (verify on hardware).
    /// </summary>
    public static class SwitchKeyboard
    {
        // Typing pace (Dec 13 2026, hardened again after the second failure):
        // Bray confirmed the keyboard model is exactly as coded — the cursor
        // starts on '1', D-pad navigates, A types — so the two reproducible
        // name failures ("22" for "redx", then a failed name for "blackx")
        // are input delivery, not logic: the 40/40 ms D-pad taps that work
        // on the canvas are too short for the menu to register reliably, and
        // the 50/50 ms A taps get swallowed too. Menus poll differently from
        // the canvas, so the typing holds are long (150 ms — a normal human
        // press, well under the D-pad auto-repeat threshold) with a 300 ms
        // commit pause after each character. Slow is fine here: a correct
        // name beats a fast wrong one.
        private const float TypeDpadHoldMs = 150f;
        private const float TypeDpadReleaseMs = 150f;
        private const float TypeAHoldMs = 150f;
        private const float TypeAReleaseMs = 150f;
        private const float TypeCharCommitDelayMs = 300f;

        private static readonly Dictionary<char, (int Row, int Col)> KeyPositions = new()
        {
            // Row 0: 1 2 3 4 5 6 7 8 9 0
            ['1'] = (0, 0),
            ['2'] = (0, 1),
            ['3'] = (0, 2),
            ['4'] = (0, 3),
            ['5'] = (0, 4),
            ['6'] = (0, 5),
            ['7'] = (0, 6),
            ['8'] = (0, 7),
            ['9'] = (0, 8),
            ['0'] = (0, 9),
            // Row 1: q w e r t y u i o p
            ['q'] = (1, 0),
            ['w'] = (1, 1),
            ['e'] = (1, 2),
            ['r'] = (1, 3),
            ['t'] = (1, 4),
            ['y'] = (1, 5),
            ['u'] = (1, 6),
            ['i'] = (1, 7),
            ['o'] = (1, 8),
            ['p'] = (1, 9),
            // Row 2: a s d f g h j k l
            ['a'] = (2, 0),
            ['s'] = (2, 1),
            ['d'] = (2, 2),
            ['f'] = (2, 3),
            ['g'] = (2, 4),
            ['h'] = (2, 5),
            ['j'] = (2, 6),
            ['k'] = (2, 7),
            ['l'] = (2, 8),
            // Row 3: z x c v b n m
            ['z'] = (3, 0),
            ['x'] = (3, 1),
            ['c'] = (3, 2),
            ['v'] = (3, 3),
            ['b'] = (3, 4),
            ['n'] = (3, 5),
            ['m'] = (3, 6),
        };

        /// <summary>
        /// Types <paramref name="name"/> on the keyboard, starting from the
        /// cursor's position on '1'. Only lowercase letters a-z and digits 0-9
        /// are supported in v1 (no Shift key, no Space — see ChainInterlude).
        /// </summary>
        public static void TypeName(ISwitchOutput output, string name)
        {
            string? error = ChainInterlude.ValidateName(name);
            if (error != null)
                throw new ArgumentException(error, nameof(name));

            // The cursor starts on '1' (0, 0) every time the name menu opens.
            int row = 0;
            int col = 0;

            foreach (char c in name)
            {
                var (targetRow, targetCol) = KeyPositions[c];

                // Vertical first, then horizontal; every intermediate key is a
                // regular letter/digit key for this charset.
                while (row < targetRow)
                {
                    output.Tap(DPad.DOWN, TypeDpadHoldMs, TypeDpadReleaseMs);
                    row++;
                }
                while (row > targetRow)
                {
                    output.Tap(DPad.UP, TypeDpadHoldMs, TypeDpadReleaseMs);
                    row--;
                }
                while (col < targetCol)
                {
                    output.Tap(DPad.RIGHT, TypeDpadHoldMs, TypeDpadReleaseMs);
                    col++;
                }
                while (col > targetCol)
                {
                    output.Tap(DPad.LEFT, TypeDpadHoldMs, TypeDpadReleaseMs);
                    col--;
                }

                output.Tap(Button.A, TypeAHoldMs, TypeAReleaseMs);
                // Let the character register before navigating to the next key.
                output.Delay(TypeCharCommitDelayMs);
                // The cursor stays on the typed key; track it for the next letter.
            }
        }
    }

    /// <summary>
    /// The input sequence that runs between drawings in a chain: save the
    /// finished drawing (name it, confirm it) and start the next one
    /// (keep creating, pick its type, open a blank canvas). Verified in-game
    /// by Bray, Dec 12 2026 — see chain-plan.md §3 for the full flow.
    ///
    /// The chain plays back blind with no error recovery, so every menu step
    /// gets a generous wait (a few seconds is nothing next to an hour-long
    /// drawing, and a laggy menu load is what desyncs a chain).
    ///
    /// NOTE: there is deliberately NO canvas homing anywhere in the
    /// interlude. Homing happens at the start of each drawing instead
    /// (DrawImage with HomeToTopLeft=true, like the single-image flow):
    /// the fresh canvas opens with the cursor centered, and the drawer
    /// re-grounds it at (0,0) via the toolbar before drawing. The old
    /// center-origin routing (see CanvasDrawer.CursorStartX/Y and
    /// CreationTypeInfo) trusted that center and put the outline ~1 cell
    /// off on hardware, Dec 13 2026 — corner pixels fell off-canvas and
    /// the bucket fill leaked.
    /// </summary>
    public static class ChainInterlude
    {
        // The name keyboard has swallowed short menu inputs on hardware. Use
        // the same deliberate press used while typing for the two PLUS inputs
        // that accept and submit the entered name.
        private const float NameAcceptPlusHoldMs = 150f;
        private const float NameAcceptPlusReleaseMs = 150f;

        /// <summary>Wait after a menu opens / a confirm lands (Switch 2 / Switch 1).</summary>
        public static int MenuDelayMs(SwitchVersion version) =>
            version == SwitchVersion.Switch1 ? 2500 : 1500;

        /// <summary>
        /// Wait after a drawing ends, before the first PLUS of the save half
        /// (Switch 2 / Switch 1). Dec 13 2026 pacing fix: the old 100 ms gap
        /// let the save PLUS land on the canvas mid-drawing when the game
        /// lagged ~25% behind the board's fixed playback over a long drawing
        /// (~150 s behind by the end of a ~10-minute drawing on Switch 2) —
        /// PLUS finishes the drawing, so one early PLUS poisons the whole
        /// chain. A lagging game needs time to finish rendering the drawing
        /// before PLUS fires; 5 s covers the residual lag once draw-phase
        /// pacing (CanvasDrawer) keeps the game in sync. Switch 1 is slower
        /// everywhere, as usual.
        /// </summary>
        public static int DrawToSaveGapMs(SwitchVersion version) =>
            version == SwitchVersion.Switch1 ? 7500 : 5000;

        /// <summary>
        /// Wait after the finish PLUS opens the name-entry keyboard, before
        /// typing starts (Switch 2 / Switch 1). Dec 13 2026: the old 1500 ms
        /// menu delay left the whole name untyped on hardware — the keyboard
        /// was still opening when the typing burst ran, so every letter was
        /// swallowed. Raised to 5 s after the second name failure the same
        /// day: the menu is clearly slower to settle than the canvas, and a
        /// couple of extra seconds here are nothing next to a 4-minute draw.
        /// Switch 1 is slower everywhere, as usual.
        /// </summary>
        public static int NamePromptSettleMs(SwitchVersion version) =>
            version == SwitchVersion.Switch1 ? 6000 : 5000;

        /// <summary>Wait after the last typed character before accepting the name.</summary>
        public static int NameTypingSettleMs(SwitchVersion version) =>
            version == SwitchVersion.Switch1 ? 1500 : 1000;

        /// <summary>Wait after accepting the autocorrect suggestion (Switch 2 / Switch 1).</summary>
        public static int AutocorrectDelayMs(SwitchVersion version) =>
            version == SwitchVersion.Switch1 ? 2000 : 1500;

        // Short pauses while moving the highlight on the "keep creating" screen.
        private const int KeepCreatingDownDelayMs = 300;
        private const int KeepCreatingLeftDelayMs = 500;

        /// <summary>
        /// Validates a chain drawing name. Returns null when valid, otherwise
        /// a human-readable reason. V1 rules: 1-12 chars, lowercase letters
        /// a-z and digits 0-9 only (the Shift key's one-shot vs toggle
        /// behaviour is unknown, and the wide Space key's navigation is fuzzy,
        /// so capitals/spaces/symbols are out for now).
        /// </summary>
        public static string? ValidateName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "A drawing needs a name (1-12 lowercase letters or digits).";
            if (name.Length > 12)
                return $"Name \"{name}\" is {name.Length} characters; the game only allows 12.";
            foreach (char c in name)
            {
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')))
                    return $"Name \"{name}\" contains '{c}'; chain names can only use lowercase letters a-z and digits 0-9 (no capitals, spaces or symbols in v1).";
            }
            return null;
        }

        /// <summary>
        /// Default name for a queued image, from its file name: lowercased,
        /// non-alphanumerics stripped, truncated to 12 chars. Falls back to
        /// artN, and appends a number when the name is already taken.
        /// </summary>
        public static string DeriveDefaultName(
            string filePath,
            IEnumerable<string> takenNames,
            int fallbackIndex
        )
        {
            string stem = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
            string clean = new string(
                stem.Where(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')).ToArray()
            );
            if (clean.Length == 0)
                clean = $"art{fallbackIndex}";
            if (clean.Length > 12)
                clean = clean[..12];

            var taken = new HashSet<string>(takenNames);
            if (!taken.Contains(clean))
                return clean;

            for (int n = 2; n < 100; n++)
            {
                string suffix = n.ToString();
                string candidate =
                    clean.Length + suffix.Length > 12
                        ? clean[..(12 - suffix.Length)] + suffix
                        : clean + suffix;
                if (!taken.Contains(candidate))
                    return candidate;
            }
            return clean[..Math.Min(clean.Length, 10)] + fallbackIndex;
        }

        /// <summary>
        /// Full interlude between two drawings: save the finished one
        /// (<paramref name="saveName"/>) and start the next one of
        /// <paramref name="nextType"/>.
        /// </summary>
        public static void WriteFullInterlude(
            ISwitchOutput output,
            string saveName,
            CreationType nextType,
            SwitchVersion version
        )
        {
            WriteSaveHalf(output, saveName, version);
            WriteStartNextHalf(output, nextType, version);
        }

        /// <summary>
        /// Save half — runs after EVERY drawing, including the last one.
        /// PLUS to finish, type the name, PLUS to accept the autocorrect,
        /// PLUS to submit, PLUS for singular (pre-filled), PLUS to submit
        /// after verify, PLUS to skip trait/vibe/lighting. Leaves the game
        /// on the saved screen.
        /// </summary>
        public static void WriteSaveHalf(
            ISwitchOutput output,
            string saveName,
            SwitchVersion version
        )
        {
            string? error = ValidateName(saveName);
            if (error != null)
                throw new ArgumentException(error, nameof(saveName));

            int menuDelay = MenuDelayMs(version);

            output.ReleaseAll();
            // Not a token pause: this is the draw->save gap (see
            // DrawToSaveGapMs). The drawing must be fully rendered before
            // the first PLUS fires, or PLUS finishes it mid-drawing.
            output.Delay(DrawToSaveGapMs(version));

            // Finish the drawing; opens the "What kind of thing is this?" name menu.
            output.Tap(Button.PLUS);
            // Not the token menu delay: the keyboard needs longer to be ready
            // than a plain confirm screen (see NamePromptSettleMs).
            output.Delay(NamePromptSettleMs(version));

            SwitchKeyboard.TypeName(output, saveName);

            // Give the game time to finish processing the final character,
            // then use long menu presses for both name-accept inputs. These
            // are longer than the default 25 ms tap because name-keyboard
            // inputs have been swallowed at the default duration on hardware.
            output.Delay(NameTypingSettleMs(version));
            output.Tap(Button.PLUS, NameAcceptPlusHoldMs, NameAcceptPlusReleaseMs);
            output.Delay(AutocorrectDelayMs(version));
            output.Tap(Button.PLUS, NameAcceptPlusHoldMs, NameAcceptPlusReleaseMs);
            output.Delay(menuDelay);

            // Singular/plural prompt — singular is pre-filled.
            output.Tap(Button.PLUS);
            output.Delay(menuDelay);

            // Submit after verifying the name and plurality.
            output.Tap(Button.PLUS);
            output.Delay(menuDelay);

            // Skip the trait / vibe / lighting settings.
            output.Tap(Button.PLUS);
            output.Delay(menuDelay);
        }

        /// <summary>
        /// Start-next half — runs between drawings only, NOT after the last one.
        /// Down + Left to select "keep creating", A to the base screen, B back
        /// to the type screen, pick the next drawing's type, A for the blank
        /// canvas. The fresh canvas opens with the cursor centered; the next
        /// drawing homes to (0,0) when it starts (DrawImage HomeToTopLeft),
        /// so the cursor position here doesn't matter.
        /// </summary>
        public static void WriteStartNextHalf(
            ISwitchOutput output,
            CreationType nextType,
            SwitchVersion version
        )
        {
            int menuDelay = MenuDelayMs(version);

            // Down then Left highlights "keep creating".
            output.Tap(DPad.DOWN);
            output.Delay(KeepCreatingDownDelayMs);
            output.Tap(DPad.LEFT);
            output.Delay(KeepCreatingLeftDelayMs);

            // Lands on the base screen, hovering on "blank base".
            output.Tap(Button.A);
            output.Delay(menuDelay);

            // B goes back to the type-selection screen.
            output.Tap(Button.B);
            output.Delay(menuDelay);

            SelectType(output, nextType, menuDelay);

            // Second A: select the blank canvas. Fresh canvas, cursor centered.
            output.Tap(Button.A);
            output.Delay(menuDelay);
        }

        /// <summary>
        /// Picks a type on the 2x3 type-selection screen. The starting hover is
        /// unknown, so first move up/left to the top-left corner ('anything') —
        /// this is menu navigation, where the highlight clamps at the edges
        /// (unlike the drawing canvas, it cannot leave the menu) — then navigate
        /// to the target type and press A. The A that selects the blank canvas
        /// afterwards is the caller's (WriteStartNextHalf step 13).
        /// </summary>
        private static void SelectType(ISwitchOutput output, CreationType type, int menuDelay)
        {
            // Home to 'anything' (top-left) from wherever the highlight starts.
            output.TapNTimes(DPad.UP, 3);
            output.TapNTimes(DPad.LEFT, 3);

            var (row, col) = CreationTypeInfo.GridPosition(type);
            for (int i = 0; i < row; i++)
                output.Tap(DPad.DOWN);
            for (int i = 0; i < col; i++)
                output.Tap(DPad.RIGHT);

            output.Tap(Button.A);
            output.Delay(menuDelay);
        }
    }

    /// <summary>
    /// Fits a queued image onto its type's canvas: scales it to fit INSIDE the
    /// canvas (preserving aspect, never upscaling — same as the single-image
    /// flow, which only ever downscales) and pads it to the full canvas size
    /// with transparent margins, centered. Transparent pixels are never drawn
    /// (the quantizer maps alpha &lt;= 128 to "no pixel"), so the padding is
    /// inert and the art lands centered on the canvas.
    ///
    /// Never overflow the canvas: an overflowing route would drive the cursor
    /// off-canvas, which cannot draw. The returned bitmap is a fresh copy
    /// owned by the caller; dispose it after drawing.
    /// </summary>
    public static class ChainImagePrep
    {
        public static SKBitmap FitAndPadToCanvas(SKBitmap source, CanvasSpec spec)
        {
            float scale = Math.Min(
                1f,
                Math.Min(spec.Width / (float)source.Width, spec.Height / (float)source.Height)
            );
            int scaledWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
            int scaledHeight = Math.Max(1, (int)Math.Round(source.Height * scale));

            SKBitmap scaled = source;
            bool ownsScaled = false;
            if (scaledWidth != source.Width || scaledHeight != source.Height)
            {
                var resized = source.Resize(
                    new SKImageInfo(scaledWidth, scaledHeight),
                    new SKSamplingOptions(SKCubicResampler.CatmullRom)
                );
                if (resized == null)
                    throw new InvalidOperationException(
                        $"Failed to resize image to {scaledWidth}x{scaledHeight}."
                    );
                scaled = resized;
                ownsScaled = true;
            }

            try
            {
                var canvas = new SKBitmap(spec.Width, spec.Height);
                using (var skCanvas = new SKCanvas(canvas))
                {
                    skCanvas.Clear(SKColors.Transparent);
                    int dx = (spec.Width - scaledWidth) / 2;
                    int dy = (spec.Height - scaledHeight) / 2;
                    skCanvas.DrawBitmap(scaled, dx, dy, new SKSamplingOptions(SKCubicResampler.CatmullRom));
                }
                return canvas;
            }
            finally
            {
                if (ownsScaled)
                    scaled.Dispose();
            }
        }
    }
}
