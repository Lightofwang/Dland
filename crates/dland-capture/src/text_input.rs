//! Pure cross-platform inline text & CJK IME editor state machine.
//!
//! Handles simultaneous `GCS_RESULTSTR` + `GCS_COMPSTR`, empty-composition backspace
//! clearing, UTF-16 surrogate pairs (emoji / CJK Extension B), and multiline caret /
//! IME underline / candidate-window line metrics.

use dland_core::annotation::{AnnotationStyle, PointF32};

/// Active inline text annotation being typed or edited via keyboard & Chinese IME.
#[derive(Debug, Clone, PartialEq)]
pub struct InlineTextEditor {
    pub pos: PointF32,
    pub content: String,
    pub ime_comp: String,
    pub style: AnnotationStyle,
    /// When `Some(id)`, committing updates an existing `AnnotationKind::Text` item in place
    /// instead of inserting a new annotation.
    pub editing_id: Option<u64>,
    pending_high_surrogate: Option<u16>,
}

/// Metrics for the active (last) line of a multiline inline text editor.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ActiveLineSlice<'a> {
    /// Zero-based line index of the caret line.
    pub line_index: usize,
    /// Committed portion of the active line before `ime_comp`.
    pub committed_prefix: &'a str,
    /// Active IME pre-edit string on the active line (empty when not composing).
    pub ime_comp: &'a str,
}

impl InlineTextEditor {
    pub fn new(pos: PointF32, style: AnnotationStyle) -> Self {
        Self {
            pos,
            content: String::new(),
            ime_comp: String::new(),
            style,
            editing_id: None,
            pending_high_surrogate: None,
        }
    }

    pub fn edit_existing(id: u64, pos: PointF32, content: String, style: AnnotationStyle) -> Self {
        Self {
            pos,
            content,
            ime_comp: String::new(),
            style,
            editing_id: Some(id),
            pending_high_surrogate: None,
        }
    }

    /// Returns `true` when there is neither committed text nor an active IME pre-edit string.
    pub fn is_empty(&self) -> bool {
        self.content.is_empty() && self.ime_comp.is_empty()
    }

    /// Returns the combined committed + active IME composition string.
    pub fn combined_text(&self) -> String {
        if self.ime_comp.is_empty() {
            self.content.clone()
        } else {
            let mut s = String::with_capacity(self.content.len() + self.ime_comp.len());
            s.push_str(&self.content);
            s.push_str(&self.ime_comp);
            s
        }
    }

    /// Processes a `WM_IME_COMPOSITION` update. Both `result` (`GCS_RESULTSTR`) and `comp`
    /// (`GCS_COMPSTR`) are processed independently so multi-clause CJK IMEs that commit and
    /// start a new composition in the same message never drop pre-edit characters, and
    /// `comp = Some("")` cleanly clears stale pre-edit text on backspace.
    pub fn on_ime_composition(&mut self, result: Option<&str>, comp: Option<&str>) -> bool {
        let mut changed = false;
        if let Some(res) = result {
            self.pending_high_surrogate = None;
            if !res.is_empty() {
                self.content.push_str(res);
                changed = true;
            }
            if comp.is_none() && !self.ime_comp.is_empty() {
                self.ime_comp.clear();
                changed = true;
            }
        }
        if let Some(c) = comp
            && self.ime_comp != c
        {
            self.ime_comp.clear();
            self.ime_comp.push_str(c);
            changed = true;
        }
        changed
    }

    /// Clears pre-edit composition on `WM_IME_ENDCOMPOSITION`.
    pub fn on_ime_end(&mut self) -> bool {
        self.pending_high_surrogate = None;
        if self.ime_comp.is_empty() {
            false
        } else {
            self.ime_comp.clear();
            true
        }
    }

    /// Processes a `WM_CHAR` UTF-16 code unit, including surrogate pairs (Emoji / CJK Ext-B).
    /// Returns `(changed, should_commit)`.
    pub fn on_wm_char(&mut self, code_unit: u32, ctrl_down: bool) -> (bool, bool) {
        if code_unit == 0x08 {
            self.pending_high_surrogate = None;
            let changed = self.content.pop().is_some();
            return (changed, false);
        }
        if code_unit == 0x0A || (code_unit == 0x0D && ctrl_down) {
            self.pending_high_surrogate = None;
            return (false, true);
        }
        if code_unit == 0x0D {
            self.pending_high_surrogate = None;
            self.content.push('\n');
            return (true, false);
        }
        if code_unit < 0x20 {
            return (false, false);
        }
        if (0xD800..=0xDBFF).contains(&code_unit) {
            self.pending_high_surrogate = Some(code_unit as u16);
            return (false, false);
        }
        if (0xDC00..=0xDFFF).contains(&code_unit) {
            if let Some(hi) = self.pending_high_surrogate.take() {
                let combined = 0x10000 + (((hi as u32 - 0xD800) << 10) | (code_unit - 0xDC00));
                if let Some(ch) = char::from_u32(combined) {
                    self.content.push(ch);
                    return (true, false);
                }
            }
            return (false, false);
        }
        self.pending_high_surrogate = None;
        if let Some(ch) = char::from_u32(code_unit) {
            self.content.push(ch);
            return (true, false);
        }
        (false, false)
    }

    /// Returns the zero-based active line index and the committed prefix on that last line
    /// so caret X/Y, IME underline, and candidate windows stay anchored after `Enter` newlines.
    pub fn active_line(&self) -> ActiveLineSlice<'_> {
        let mut line_index = 0usize;
        let mut last_start = 0usize;
        for (idx, b) in self.content.bytes().enumerate() {
            if b == b'\n' {
                line_index += 1;
                last_start = idx + 1;
            }
        }
        ActiveLineSlice {
            line_index,
            committed_prefix: &self.content[last_start..],
            ime_comp: &self.ime_comp,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn handles_simultaneous_ime_result_and_comp_and_empty_backspace_clear() {
        let mut ed = InlineTextEditor::new(PointF32::new(10.0, 20.0), AnnotationStyle::default());
        assert!(ed.on_ime_composition(None, Some("ni'hao")));
        assert_eq!(ed.combined_text(), "ni'hao");

        // Multi-clause IME commits "你好" AND immediately starts composing "shi'jie" in one message.
        assert!(ed.on_ime_composition(Some("你好"), Some("shi'jie")));
        assert_eq!(ed.content, "你好");
        assert_eq!(ed.ime_comp, "shi'jie");
        assert_eq!(ed.combined_text(), "你好shi'jie");

        // Backspacing the last composition character sends GCS_COMPSTR with length 0 -> Some("").
        assert!(ed.on_ime_composition(None, Some("")));
        assert!(ed.ime_comp.is_empty());
        assert_eq!(ed.combined_text(), "你好");
    }

    #[test]
    fn tracks_multiline_active_line_and_utf16_surrogate_pairs() {
        let mut ed = InlineTextEditor::new(PointF32::new(0.0, 0.0), AnnotationStyle::default());
        ed.content.push_str("第一行很长的标题");
        assert_eq!(ed.on_wm_char(0x0D, false), (true, false)); // Enter newline
        ed.on_ime_composition(Some("二"), Some("h"));

        let line = ed.active_line();
        assert_eq!(line.line_index, 1);
        assert_eq!(line.committed_prefix, "二");
        assert_eq!(line.ime_comp, "h");

        // Emoji 😀 = U+1F600 -> UTF-16 surrogate pair 0xD83D, 0xDE00
        assert_eq!(ed.on_wm_char(0xD83D, false), (false, false));
        assert_eq!(ed.on_wm_char(0xDE00, false), (true, false));
        assert!(ed.content.ends_with('😀'));

        // Ctrl+Enter (0x0A or 0x0D+ctrl) signals commit.
        assert_eq!(ed.on_wm_char(0x0A, true), (false, true));
        assert_eq!(ed.on_wm_char(0x0D, true), (false, true));
    }

    #[test]
    fn edit_existing_preserves_id_content_position_and_style() {
        let style = AnnotationStyle {
            font_size: 28.0,
            ..Default::default()
        };
        let mut ed = InlineTextEditor::edit_existing(
            42,
            PointF32::new(15.0, 25.0),
            "hello".to_string(),
            style.clone(),
        );
        assert_eq!(ed.editing_id, Some(42));
        assert_eq!(ed.pos, PointF32::new(15.0, 25.0));
        assert_eq!(ed.style, style);
        assert!(!ed.is_empty());
        assert_eq!(ed.on_wm_char(b'!' as u32, false), (true, false));
        assert_eq!(ed.combined_text(), "hello!");
    }
}
