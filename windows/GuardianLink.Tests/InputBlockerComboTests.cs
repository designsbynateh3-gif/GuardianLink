using GuardianLink.App.Security;
using Xunit;

namespace GuardianLink.Tests
{
    /// <summary>
    /// The full key-combination matrix for the screen lock, exercised against the pure
    /// InputBlocker.ShouldSwallow policy so every documented bypass vector is pinned by a test
    /// instead of by a real keyboard hook. One assertion per combination: if any of these ever
    /// flips to "allowed", the lock is escapable and the test fails.
    /// </summary>
    public class InputBlockerComboTests
    {
        // Digits-only lock with Enter/Backspace closed (normal lock state).
        private static InputBlocker.Options Digits() => new()
        {
            SwallowAllKeys = false,
            SwallowDangerousKeys = true,
            AllowDigitsOnly = true,
            AllowEnterBack = false
        };

        // Digits-only lock while a parent dialog owns focus (password prompt / ask-parent).
        private static InputBlocker.Options DigitsWithDialog() => new()
        {
            SwallowAllKeys = false,
            SwallowDangerousKeys = true,
            AllowDigitsOnly = true,
            AllowEnterBack = true
        };

        // Escalated dangerous-chord mode without digits-only (legacy hard tier).
        private static InputBlocker.Options DangerousOnly() => new()
        {
            SwallowAllKeys = false,
            SwallowDangerousKeys = true,
            AllowDigitsOnly = false,
            AllowEnterBack = false
        };

        private static bool Swallow(InputBlocker.Options o, uint vk,
            bool win = false, bool alt = false, bool ctrl = false, bool shift = false) =>
            InputBlocker.ShouldSwallow(vk, true, false, win, alt, ctrl, shift, o);

        // ── Windows-key family ─────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(0x5B)] // Win (left)
        [InlineData(0x5C)] // Win (right)
        public void TestWinKeyItselfSwallowed(uint vk) =>
            Assert.True(Swallow(Digits(), vk));

        [Theory]
        [InlineData(0x44, true, false, false, false)] // Win+D (show desktop)
        [InlineData(0x4C, true, false, false, false)] // Win+L (lock workstation)
        [InlineData(0x09, true, false, false, false)] // Win+Tab (Task View)
        [InlineData(0x0D, true, false, false, false)] // Win+Enter (Narrator)
        [InlineData(0x45, true, false, false, false)] // Win+E (Explorer)
        [InlineData(0x52, true, false, false, false)] // Win+R (Run dialog)
        [InlineData(0x53, true, false, false, false)] // Win+S (Search)
        [InlineData(0x58, true, false, false, false)] // Win+X (Quick Link menu)
        [InlineData(0x55, true, false, false, false)] // Win+U (Ease of Access)
        [InlineData(0x25, true, true, false, false)]  // Win+Ctrl+Left (virtual desktop prev)
        [InlineData(0x27, true, true, false, false)]  // Win+Ctrl+Right (virtual desktop next)
        [InlineData(0x53, true, false, false, true)]  // Win+Shift+S (screenshot snip)
        [InlineData(0x20, true, false, false, false)] // Win+Space (input switcher)
        public void TestWinChordsSwallowed(uint vk, bool win, bool alt, bool ctrl, bool shift) =>
            Assert.True(Swallow(Digits(), vk, win, alt, ctrl, shift));

        // ── Alt / Ctrl / Esc family ────────────────────────────────────────────────────────

        [Theory]
        [InlineData(0x09, false, true, false, false)]  // Alt+Tab
        [InlineData(0x73, false, true, false, false)]  // Alt+F4 (close app)
        [InlineData(0x20, false, true, false, false)]  // Alt+Space (window menu -> Move/Size)
        [InlineData(0x1B, false, false, true, false)]  // Ctrl+Esc (Start menu)
        [InlineData(0x1B, false, false, true, true)]   // Ctrl+Shift+Esc (Task Manager)
        [InlineData(0x73, false, false, true, false)]  // Ctrl+F4 (close tab) - dangerous-mode regression
        [InlineData(0x2E, false, false, true, true)]   // Ctrl+Alt+Delete keystrokes
        [InlineData(0x46, false, false, true, false)]  // Ctrl+F (any app chord)
        [InlineData(0x1B, false, true, false, false)]  // Alt+Esc
        public void TestAltCtrlChordsSwallowed(uint vk, bool win, bool alt, bool ctrl, bool shift) =>
            Assert.True(Swallow(Digits(), vk, win, alt, ctrl, shift));

        // ── Standalone escape keys ─────────────────────────────────────────────────────────

        [Theory]
        [InlineData(0x2C)] // PrintScreen
        [InlineData(0x1B)] // Esc
        [InlineData(0x09)] // Tab
        [InlineData(0x70)] // F1
        [InlineData(0x73)] // F4
        [InlineData(0x41)] // A (letters never pass)
        [InlineData(0x25)] // Left arrow
        [InlineData(0x14)] // CapsLock
        [InlineData(0x0D)] // Enter (closed while lock form has focus)
        [InlineData(0x08)] // Backspace (closed while lock form has focus)
        [InlineData(0x20)] // Space
        public void TestStandaloneKeysSwallowed(uint vk) =>
            Assert.True(Swallow(Digits(), vk));

        // ── The only keys allowed through: unmodified digits ───────────────────────────────

        [Theory]
        [InlineData(0x30)] // 0
        [InlineData(0x35)] // 5
        [InlineData(0x39)] // 9
        [InlineData(0x60)] // numpad 0
        [InlineData(0x69)] // numpad 9
        public void TestUnmodifiedDigitsPass(uint vk) =>
            Assert.False(Swallow(Digits(), vk));

        [Theory]
        [InlineData(0x31, true, false, false, false)]  // Win+1
        [InlineData(0x31, false, true, false, false)]  // Alt+1
        [InlineData(0x31, false, false, true, false)]  // Ctrl+1
        [InlineData(0x31, false, false, false, true)]  // Shift+1
        [InlineData(0x61, true, false, false, false)]  // Win+numpad 1
        public void TestModifiedDigitsSwallowed(uint vk, bool win, bool alt, bool ctrl, bool shift) =>
            Assert.True(Swallow(Digits(), vk, win, alt, ctrl, shift));

        [Fact]
        public void TestInjectedDigitSwallowed()
        {
            // SendInput / other-process events can never be trusted while locked.
            Assert.True(InputBlocker.ShouldSwallow(0x31, true, true, false, false, false, false, Digits()));
        }

        [Fact]
        public void TestModifierKeydownsSwallowedSoChordsNeverCompose()
        {
            Assert.True(Swallow(Digits(), 0x10)); // Shift
            Assert.True(Swallow(Digits(), 0x11)); // Ctrl
            Assert.True(Swallow(Digits(), 0x12)); // Alt
            Assert.True(Swallow(Digits(), 0x5B)); // Win
            Assert.True(Swallow(DangerousOnly(), 0x11)); // Ctrl even in dangerous tier
        }

        // ── Enter/Backspace parent-dialog window ───────────────────────────────────────────

        [Fact]
        public void TestEnterBackPassUnmodifiedOnlyWhileDialogOpen()
        {
            // Dialog open: password prompt can submit and correct typos.
            Assert.False(Swallow(DigitsWithDialog(), 0x0D));
            Assert.False(Swallow(DigitsWithDialog(), 0x08));

            // Keyups pass too (the pair must stay intact).
            Assert.False(InputBlocker.ShouldSwallow(0x0D, false, false, false, false, false, false, DigitsWithDialog()));
            Assert.False(InputBlocker.ShouldSwallow(0x08, false, false, false, false, false, false, DigitsWithDialog()));

            // No chord may ride along on them.
            Assert.True(Swallow(DigitsWithDialog(), 0x0D, ctrl: true));  // Ctrl+Enter
            Assert.True(Swallow(DigitsWithDialog(), 0x0D, alt: true));   // Alt+Enter
            Assert.True(Swallow(DigitsWithDialog(), 0x08, ctrl: true));  // Ctrl+Backspace

            // Closed again on the plain lock form.
            Assert.True(Swallow(Digits(), 0x0D));
            Assert.True(Swallow(Digits(), 0x08));
        }

        // ── Escalated dangerous tier: every modifier chord now dies ────────────────────────

        [Theory]
        [InlineData(0x73, false, false, true, false)]  // Ctrl+F4 (the legacy hole)
        [InlineData(0x09, false, true, false, false)]  // Alt+Tab
        [InlineData(0x73, false, true, false, false)]  // Alt+F4
        [InlineData(0x44, true, false, false, false)]  // Win+D
        public void TestDangerousTierSwallowsAllChords(uint vk, bool win, bool alt, bool ctrl, bool shift) =>
            Assert.True(Swallow(DangerousOnly(), vk, win, alt, ctrl, shift));

        [Fact]
        public void TestDangerousTierLeavesOrdinaryKeysAlone()
        {
            Assert.False(Swallow(DangerousOnly(), 0x41)); // A
            Assert.False(Swallow(DangerousOnly(), 0x0D)); // Enter
        }

        // ── Lock inactive: everything passes ───────────────────────────────────────────────

        [Fact]
        public void TestNoLockOptionsPassEverything()
        {
            var off = new InputBlocker.Options
            {
                SwallowAllKeys = false,
                SwallowDangerousKeys = false,
                AllowDigitsOnly = false,
                AllowEnterBack = false
            };
            Assert.False(Swallow(off, 0x41));
            Assert.False(Swallow(off, 0x5B, win: true));
            Assert.False(InputBlocker.ShouldSwallow(0x31, true, true, false, false, false, false, off));
            Assert.False(InputBlocker.ShouldSwallow(0x41, true, false, false, false, false, false, null));
        }

        // ── Hard tier: swallow absolutely everything ───────────────────────────────────────

        [Fact]
        public void TestSwallowAllTierIsAbsolute()
        {
            var hard = new InputBlocker.Options { SwallowAllKeys = true };
            Assert.True(Swallow(hard, 0x41));
            Assert.True(Swallow(hard, 0x31)); // even digits
            Assert.True(Swallow(hard, 0x0D));
            Assert.True(InputBlocker.ShouldSwallow(0x31, true, true, false, false, false, false, hard));
        }
    }
}
