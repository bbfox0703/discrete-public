//! AOB pattern builder.
//!
//! A minimal x86 *length* decoder plus a Cheat-Engine-style pattern builder:
//! it walks a byte window instruction by instruction and emits
//! `"48 89 5C 24 08 E8 ?? ?? ?? ??"`, wildcarding rel8/rel32 branch
//! immediates and the disp32 of `mod=00 rm=101` ModRM operands. The rule is
//! "conservative wildcarding": on any opcode the decoder does not recognise it
//! stops, and the rest of the window stays literal.
//!
//! The window is a byte count, so it usually ends inside an instruction. The
//! operand bytes of that instruction that are in the window are wildcarded like
//! any other; the decoder looks past the window to find them.
//!
//! The ISA mode is an argument, never the pointer width of the build, so an
//! x86_64 and an i686 build give the same result for the same mode:
//!
//! * 64-bit: `mod=00 rm=101` is RIP-relative; `A0..A3` carry an 8-byte moffs,
//!   kept literal. `tools/verify/r2_golden.py` pins this mode's output.
//! * 32-bit: `40..4F` are INC/DEC, not REX; `mod=00 rm=101`, SIB `mod=00
//!   base=101` and the 4-byte moffs of `A0..A3` are absolute addresses and are
//!   wildcarded. A 4-byte operand that *may* be an absolute address (see
//!   [`imm32_may_be_address`] and the `mod=10` disp32) stays literal and its
//!   position is reported: only the host can tell an address from a constant,
//!   because that takes a look at its memory map.
//!
//! Decoder limits that callers see:
//!
//! * at most five legacy prefix bytes are consumed (`pos < 5`); a sixth is
//!   decoded as an opcode;
//! * a single REX byte is consumed; a second one is an "unknown" opcode;
//! * a 0x67 prefix is consumed but changes no operand size;
//! * the 0x66 demotion only touches 4-byte, non-relative, non-moffs immediates.
//!
//! The decoder is a pure function over a byte slice: it never touches host
//! memory. The slice must be a copy the caller owns, never live game memory.

use std::ffi::c_char;

use crate::ffi::guard;

/// Per-opcode metadata.
#[derive(Clone, Copy, Default, Debug)]
struct OpcodeInfo {
    /// A ModRM byte follows the opcode (drives SIB / disp / RIP-relative).
    has_modrm: bool,
    /// Bytes of immediate following any displacement (0/1/2/3/4/8).
    imm_size: i32,
    /// The immediate is a relative branch target, to be wildcarded.
    rel_imm: bool,
    /// The immediate is an absolute memory address (32-bit moffs32), to be wildcarded.
    abs_imm: bool,
    /// The decoder does not know this opcode: bail.
    unknown: bool,
    /// RET / RETF / IRET / unconditional JMP: ends the flow.
    terminal: bool,
}

impl OpcodeInfo {
    const fn imm(n: i32) -> Self {
        Self { has_modrm: false, imm_size: n, rel_imm: false, abs_imm: false, unknown: false, terminal: false }
    }
    const fn abs_imm(n: i32) -> Self {
        Self { has_modrm: false, imm_size: n, rel_imm: false, abs_imm: true, unknown: false, terminal: false }
    }
    const fn modrm(n: i32) -> Self {
        Self { has_modrm: true, imm_size: n, rel_imm: false, abs_imm: false, unknown: false, terminal: false }
    }
    const fn rel(n: i32) -> Self {
        Self { has_modrm: false, imm_size: n, rel_imm: true, abs_imm: false, unknown: false, terminal: false }
    }
    const fn unknown() -> Self {
        Self { has_modrm: false, imm_size: 0, rel_imm: false, abs_imm: false, unknown: true, terminal: false }
    }
    const fn terminal(self) -> Self {
        Self { terminal: true, ..self }
    }
}

/// One-byte opcode map. The order of the `if` chain matters: several tests
/// overlap (e.g. 0xA8/0xA9 are checked before the 0xA4..0xAF range) and the
/// first match wins.
fn lookup_1b(op: u8, is_64bit: bool) -> OpcodeInfo {
    // 32-bit-only 1-byte opcodes in 0x00..=0x3F (PUSH/POP ES/CS/SS/DS, DAA/DAS/AAA/AAS).
    if !is_64bit
        && matches!(
            op,
            0x06 | 0x07 | 0x0E | 0x16 | 0x17 | 0x1E | 0x1F | 0x27 | 0x2F | 0x37 | 0x3F
        )
    {
        return OpcodeInfo::default();
    }
    // 0x00..0x3F arithmetic rows: lo 4 = AL,imm8; lo 5 = eAX,imm32; else r/m.
    // (0x0F never gets here; 0x26/2E/36/3E only reach this as the 6th+
    // prefix byte, and then decode as ModRM forms.)
    if op <= 0x3F {
        return match op & 0x7 {
            4 => OpcodeInfo::imm(1),
            5 => OpcodeInfo::imm(4),
            _ => OpcodeInfo::modrm(0),
        };
    }
    // 0x40..0x4F: standalone REX is unknown in 64-bit mode; in 32-bit mode
    // these are single-byte INC/DEC r32 instructions.
    if (0x40..=0x4F).contains(&op) {
        return if is_64bit { OpcodeInfo::unknown() } else { OpcodeInfo::default() };
    }
    // PUSH / POP r32/r64.
    if (0x50..=0x5F).contains(&op) {
        return OpcodeInfo::default();
    }
    // 32-bit PUSHAD / POPAD.
    if !is_64bit && (op == 0x60 || op == 0x61) {
        return OpcodeInfo::default();
    }
    if op == 0x68 {
        return OpcodeInfo::imm(4); // PUSH imm32
    }
    if op == 0x6A {
        return OpcodeInfo::imm(1); // PUSH imm8
    }
    if op == 0x69 {
        return OpcodeInfo::modrm(4); // IMUL r, r/m, imm32
    }
    if op == 0x6B {
        return OpcodeInfo::modrm(1); // IMUL r, r/m, imm8
    }
    if (0x60..=0x6F).contains(&op) {
        return OpcodeInfo::unknown();
    }
    // Jcc rel8.
    if (0x70..=0x7F).contains(&op) {
        return OpcodeInfo::rel(1);
    }
    // Group 1.
    if op == 0x80 {
        return OpcodeInfo::modrm(1);
    }
    if op == 0x81 {
        return OpcodeInfo::modrm(4);
    }
    if op == 0x82 {
        return if is_64bit { OpcodeInfo::unknown() } else { OpcodeInfo::modrm(1) };
    }
    if op == 0x83 {
        return OpcodeInfo::modrm(1);
    }
    // TEST / XCHG / MOV / LEA / MOV seg / POP r/m.
    if (0x84..=0x8F).contains(&op) {
        return OpcodeInfo::modrm(0);
    }
    // NOP / XCHG eAX / CWD / WAIT / PUSHF / POPF / SAHF / LAHF.
    if (0x90..=0x9F).contains(&op) {
        return OpcodeInfo::default();
    }
    // MOV moffs: 8-byte offset in 64-bit mode; 4-byte absolute address
    // (wildcarded) in 32-bit mode.
    if (0xA0..=0xA3).contains(&op) {
        return if is_64bit { OpcodeInfo::imm(8) } else { OpcodeInfo::abs_imm(4) };
    }
    if op == 0xA8 {
        return OpcodeInfo::imm(1);
    }
    if op == 0xA9 {
        return OpcodeInfo::imm(4);
    }
    if (0xA4..=0xAF).contains(&op) {
        return OpcodeInfo::default(); // string ops
    }
    if (0xB0..=0xB7).contains(&op) {
        return OpcodeInfo::imm(1); // MOV r8, imm8
    }
    if (0xB8..=0xBF).contains(&op) {
        return OpcodeInfo::imm(4); // MOV r32, imm32 (imm64 with REX.W, see decode_one)
    }
    if op == 0xC0 || op == 0xC1 {
        return OpcodeInfo::modrm(1); // group 2 shift, imm8
    }
    if op == 0xC2 {
        return OpcodeInfo::imm(2).terminal(); // RET imm16
    }
    if op == 0xC3 {
        return OpcodeInfo::default().terminal(); // RET
    }
    if op == 0xC6 {
        return OpcodeInfo::modrm(1); // MOV r/m8, imm8
    }
    if op == 0xC7 {
        return OpcodeInfo::modrm(4); // MOV r/m32, imm32
    }
    if op == 0xC8 {
        return OpcodeInfo::imm(3); // ENTER imm16, imm8
    }
    if op == 0xC9 {
        return OpcodeInfo::default(); // LEAVE
    }
    if op == 0xCA {
        return OpcodeInfo::imm(2).terminal(); // RETF imm16
    }
    if op == 0xCB {
        return OpcodeInfo::default().terminal(); // RETF
    }
    if op == 0xCC {
        return OpcodeInfo::default(); // INT3
    }
    if op == 0xCD {
        return OpcodeInfo::imm(1); // INT imm8
    }
    if op == 0xCF {
        return OpcodeInfo::default().terminal(); // IRET
    }
    // 0xC4 / 0xC5 (VEX) and 0xCE fall through to "unknown" at the end.
    if (0xD0..=0xD3).contains(&op) {
        return OpcodeInfo::modrm(0); // shift by 1 / CL
    }
    if op == 0xD7 {
        return OpcodeInfo::default(); // XLAT
    }
    if op == 0xD4 || op == 0xD5 || op == 0xD6 {
        return OpcodeInfo::unknown();
    }
    if (0xD8..=0xDF).contains(&op) {
        return OpcodeInfo::modrm(0); // x87
    }
    if (0xE0..=0xE3).contains(&op) {
        return OpcodeInfo::rel(1); // LOOPcc / JrCXZ rel8
    }
    if (0xE4..=0xE7).contains(&op) {
        return OpcodeInfo::imm(1); // IN / OUT imm8
    }
    if op == 0xE8 {
        return OpcodeInfo::rel(4); // CALL rel32
    }
    if op == 0xE9 {
        return OpcodeInfo::rel(4).terminal(); // JMP rel32
    }
    if op == 0xEA {
        return OpcodeInfo::unknown(); // far JMP, invalid in 64-bit mode
    }
    if op == 0xEB {
        return OpcodeInfo::rel(1).terminal(); // JMP rel8
    }
    if (0xEC..=0xEF).contains(&op) {
        return OpcodeInfo::default(); // IN / OUT DX
    }
    if op == 0xF1 || op == 0xF4 || op == 0xF5 {
        return OpcodeInfo::default(); // INT1 / HLT / CMC
    }
    if (0xF8..=0xFD).contains(&op) {
        return OpcodeInfo::default(); // CLC / STC / CLI / STI / CLD / STD
    }
    // Groups 3 / 4 / 5: ModRM; group 3's immediate and group 5's terminal
    // flag depend on ModRM.reg and are resolved in decode_one.
    if op == 0xF6 || op == 0xF7 || op == 0xFE || op == 0xFF {
        return OpcodeInfo::modrm(0);
    }
    // Everything else (incl. 0xF0/F2/F3 reached as a 6th prefix byte).
    OpcodeInfo::unknown()
}

/// Two-byte (0x0F xx) opcode map. First match wins, as in [`lookup_1b`].
fn lookup_0f(op2: u8) -> OpcodeInfo {
    if (0x80..=0x8F).contains(&op2) {
        return OpcodeInfo::rel(4); // Jcc rel32
    }
    if (0x71..=0x73).contains(&op2) {
        return OpcodeInfo::modrm(1); // SSE shift-imm group
    }
    // No-operand forms: SYSCALL / CLTS / SYSRET / WBINVD / UD2 / WRMSR / RDTSC
    // / RDMSR / RDPMC / SYSENTER / SYSEXIT / PUSH-POP FS-GS / CPUID.
    if matches!(
        op2,
        0x05 | 0x07 | 0x09 | 0x0B | 0x30 | 0x31 | 0x32 | 0x33 | 0x34 | 0x35 | 0xA0 | 0xA1 | 0xA2
            | 0xA8 | 0xA9
    ) {
        return OpcodeInfo::default();
    }
    if (0x90..=0x9F).contains(&op2) {
        return OpcodeInfo::modrm(0); // SETcc
    }
    if op2 == 0xA4 || op2 == 0xAC || op2 == 0xBA {
        return OpcodeInfo::modrm(1); // SHLD / SHRD imm8, BT group imm8
    }
    if op2 == 0xA5 || op2 == 0xAD {
        return OpcodeInfo::modrm(0); // SHLD / SHRD CL
    }
    if matches!(op2, 0x70 | 0xC2 | 0xC4 | 0xC5 | 0xC6) {
        return OpcodeInfo::modrm(1); // PSHUF / CMPPS / PINSRW / PEXTRW / SHUFPS
    }
    if (0xC8..=0xCF).contains(&op2) {
        return OpcodeInfo::default(); // BSWAP
    }
    // Default: ModRM, no immediate.
    OpcodeInfo::modrm(0)
}

/// 32-bit mode: whether the imm32 of a one-byte-opcode instruction can hold an
/// absolute address. `reg` is the ModRM reg field (0 when there is no ModRM).
///
/// Opcodes that load, store, pass, compare or index from a pointer qualify.
/// Those whose immediate is a bit mask or a factor (AND / OR / XOR / ADC / SBB
/// / TEST / IMUL) never do: a mask such as 0x00FF0000 would otherwise be taken
/// for whatever happens to be mapped there, and over-wildcarding makes a
/// pattern ambiguous.
fn imm32_may_be_address(op: u8, reg: u8) -> bool {
    match op {
        0x68              // PUSH imm32
        | 0xB8..=0xBF     // MOV r32, imm32
        | 0xC7            // MOV r/m32, imm32
        | 0x05 | 0x2D | 0x3D => true, // ADD / SUB / CMP eAX, imm32
        0x81 => matches!(reg, 0 | 5 | 7), // ADD / SUB / CMP r/m32, imm32
        _ => false,
    }
}

/// One decoded instruction. Offsets are relative to the instruction start;
/// -1 = absent.
#[derive(Clone, Copy, Debug)]
struct Decoded {
    length: i32,
    imm_offset: i32,
    imm_size: i32,
    disp_offset: i32,
    disp_size: i32,
    rel_imm: bool,
    abs_imm: bool,
    /// The disp32 is RIP-relative (64-bit mode).
    rel_disp: bool,
    /// The disp32 is an absolute address with no base register (32-bit mode).
    abs_disp: bool,
    /// The 4-byte immediate / displacement may be an absolute address (32-bit
    /// mode); the host decides.
    addr_imm: bool,
    addr_disp: bool,
    valid: bool,
    terminal: bool,
}

impl Default for Decoded {
    fn default() -> Self {
        Self {
            length: 0,
            imm_offset: -1,
            imm_size: 0,
            disp_offset: -1,
            disp_size: 0,
            rel_imm: false,
            abs_imm: false,
            rel_disp: false,
            abs_disp: false,
            addr_imm: false,
            addr_disp: false,
            valid: true,
            terminal: false,
        }
    }
}

impl Decoded {
    fn invalid(mut self) -> Self {
        self.valid = false;
        self
    }
}

/// Decodes the instruction at the start of `p` in either 64-bit (`is_64bit = true`)
/// or 32-bit protected (`is_64bit = false`) mode.
fn decode_one_mode(p: &[u8], is_64bit: bool) -> Decoded {
    let d = Decoded::default();
    if p.is_empty() {
        return d.invalid();
    }

    // Truncating. It only matters for windows of 2 GiB or more (a negative
    // bound makes the decoder bail at once; a truncated one shortens the
    // window) and keeps every read below inside `p`, since the bound is never
    // larger than `p.len()`.
    let avail = p.len() as i32;
    let byte = |i: i32| p[i as usize];

    let mut pos: i32 = 0;
    let mut has_op_size = false;
    let mut rex: u8 = 0;

    // Legacy prefixes, at most five bytes.
    while pos < avail && pos < 5 {
        match byte(pos) {
            0xF0 | 0xF2 | 0xF3 | 0x26 | 0x2E | 0x36 | 0x3E | 0x64 | 0x65 => pos += 1,
            0x66 => {
                has_op_size = true;
                pos += 1;
            }
            // 0x67 is consumed but changes nothing.
            0x67 => pos += 1,
            _ => break,
        }
    }
    if pos >= avail {
        return d.invalid();
    }

    // One REX prefix (64-bit mode only; in 32-bit mode 0x40..=0x4F are INC/DEC).
    if is_64bit && (byte(pos) & 0xF0) == 0x40 {
        rex = byte(pos);
        pos += 1;
        if pos >= avail {
            return d.invalid();
        }
    }

    // Opcode: 1, 2 or 3 bytes.
    let mut info;
    let op_len: i32;
    let op = byte(pos);
    if op == 0x0F {
        if pos + 1 >= avail {
            return d.invalid();
        }
        let op2 = byte(pos + 1);
        if op2 == 0x38 || op2 == 0x3A {
            // Three-byte escape: ModRM, plus imm8 for the 0x3A bank. The
            // third opcode byte is only bounds-checked, never inspected.
            if pos + 2 >= avail {
                return d.invalid();
            }
            info = OpcodeInfo::modrm(if op2 == 0x3A { 1 } else { 0 });
            op_len = 3;
        } else {
            info = lookup_0f(op2);
            op_len = 2;
        }
    } else {
        info = lookup_1b(op, is_64bit);
        op_len = 1;
    }
    pos += op_len;
    if info.unknown {
        return Decoded { length: pos, ..d.invalid() };
    }
    let mut d = Decoded { terminal: info.terminal, ..d };
    let mut modrm_reg: u8 = 0;

    if info.has_modrm {
        if pos >= avail {
            return d.invalid();
        }
        let modrm = byte(pos);
        pos += 1;
        let md = modrm >> 6;
        let rm = modrm & 0x7;
        let reg = (modrm >> 3) & 0x7;
        modrm_reg = reg;

        // Group 3: only TEST (reg 0/1) carries an immediate.
        if op_len == 1 && (op == 0xF6 || op == 0xF7) && reg <= 1 {
            info.imm_size = if op == 0xF6 { 1 } else { 4 };
        }
        // Group 5: FF /4 (JMP r/m) and FF /5 (JMP far) end the flow.
        if op_len == 1 && op == 0xFF && (reg == 4 || reg == 5) {
            d.terminal = true;
        }

        let mut sib = false;
        let mut disp_size: i32 = 0;
        // Wildcarded: RIP-relative in 64-bit mode, absolute in 32-bit mode.
        let mut direct_disp = false;
        match md {
            0 => {
                if rm == 4 {
                    sib = true;
                } else if rm == 5 {
                    disp_size = 4;
                    direct_disp = true;
                }
            }
            1 => {
                sib = rm == 4;
                disp_size = 1;
            }
            2 => {
                sib = rm == 4;
                disp_size = 4;
                // `[reg + disp32]` indexes a fixed table when the disp32 is an
                // address, and a field of a large object when it is not.
                d.addr_disp = !is_64bit;
            }
            _ => {} // register operand
        }

        if sib {
            if pos >= avail {
                return d.invalid();
            }
            let base = byte(pos) & 0x7;
            pos += 1;
            // mod=00 + SIB base=101: disp32, no base. Not RIP-relative in 64-bit
            // mode (kept literal); in 32-bit mode it encodes [index*scale + abs32]
            // (e.g. jump tables) whose absolute address moves across runs.
            if md == 0 && base == 5 {
                disp_size = 4;
                if !is_64bit {
                    direct_disp = true;
                }
            }
        }

        if disp_size > 0 {
            if pos + disp_size > avail {
                return d.invalid();
            }
            d.disp_offset = pos;
            d.disp_size = disp_size;
            d.rel_disp = direct_disp && is_64bit;
            d.abs_disp = direct_disp && !is_64bit;
            pos += disp_size;
        }
    }

    // REX.W + B8..BF: MOV r64, imm64 (64-bit mode only; rex == 0 in 32-bit).
    if is_64bit && (0xB8..=0xBF).contains(&op) && op_len == 1 && (rex & 0x08) != 0 {
        info.imm_size = 8;
    }

    // 0x66 demotes 32-bit data immediates (never branch rel32 or moffs32) to 16-bit.
    if has_op_size && info.imm_size == 4 && !info.rel_imm && !info.abs_imm {
        info.imm_size = 2;
    }

    if info.imm_size > 0 {
        if pos + info.imm_size > avail {
            return d.invalid();
        }
        d.imm_offset = pos;
        d.imm_size = info.imm_size;
        d.rel_imm = info.rel_imm;
        d.abs_imm = info.abs_imm;
        d.addr_imm = !is_64bit
            && op_len == 1
            && info.imm_size == 4
            && !info.rel_imm
            && !info.abs_imm
            && imm32_may_be_address(op, modrm_reg);
        pos += info.imm_size;
    }

    d.length = pos;
    d
}

/// Rust mirror of the C++ `Discrete::Aob::PatternResult`, whose `bytes` field
/// is always `input[..length]` and so is not duplicated here.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct PatternResult {
    /// CE-style pattern: uppercase hex, `??` for wildcards, single spaces.
    pub pattern: String,
    /// Parallel to `input[..length]`; true = `??`.
    pub wildcard_mask: Vec<bool>,
    /// Bytes the pattern covers (trimmed at a terminal instruction).
    pub length: usize,
    /// Instructions that lie wholly inside the pattern.
    pub instruction_count: usize,
    /// CALL/JMP/Jcc relative immediates wildcarded.
    pub rel_branch_count: usize,
    /// RIP-relative ModRM disp32 fields wildcarded (64-bit mode).
    pub rip_rel_count: usize,
    /// Absolute disp32 / moffs32 fields wildcarded (32-bit mode).
    pub abs_addr_count: usize,
    /// Ascending byte offsets of 4-byte operands left literal that may hold an
    /// absolute address (32-bit mode).
    pub addr_candidates: Vec<usize>,
    pub decoder_bailed: bool,
    /// Byte offset of the instruction with the unknown opcode (when bailed).
    pub bailed_at: usize,
    pub stopped_at_terminal: bool,
    /// The input length.
    pub requested_length: usize,
}

const HEX: &[u8; 16] = b"0123456789ABCDEF";

/// More bytes than any instruction the decoder accepts: five prefixes, REX, a
/// three-byte opcode, ModRM, SIB, a disp32 and the widest immediate.
const DECODE_WINDOW: usize = 24;

/// Builds the AOB pattern for `bytes` in 64-bit mode.
pub fn build_pattern(bytes: &[u8], stop_at_terminal: bool) -> PatternResult {
    build_pattern_for_mode(bytes, bytes.len(), stop_at_terminal, 64)
}

/// Builds the AOB pattern for `bytes[..len]` in either 32-bit (`bitness == 32`)
/// or 64-bit (`bitness == 64`) ISA mode. `bytes[len..]` is what follows the
/// window in memory, as much of it as the caller could read. With
/// `stop_at_terminal`, the pattern ends at the first RET / RETF / IRET /
/// unconditional JMP (incl. `FF /4`, `FF /5`) that is followed by more bytes.
pub fn build_pattern_for_mode(bytes: &[u8], len: usize, stop_at_terminal: bool, bitness: u32) -> PatternResult {
    let is_64bit = bitness != 32;
    let mut len = len.min(bytes.len());
    let mut r = PatternResult {
        length: len,
        requested_length: len,
        wildcard_mask: vec![false; len],
        ..PatternResult::default()
    };

    let mut cursor = 0usize;
    while cursor < len {
        // Zeros stand in for bytes the caller could not read. They cannot move a
        // field that begins before them: everything that decides where a field
        // begins precedes it.
        let mut insn = [0u8; DECODE_WINDOW];
        let known = &bytes[cursor..bytes.len().min(cursor + DECODE_WINDOW)];
        insn[..known.len()].copy_from_slice(known);
        let d = decode_one_mode(&insn, is_64bit);
        if !d.valid || d.length == 0 {
            r.decoder_bailed = true;
            r.bailed_at = cursor;
            break; // rest stays literal
        }
        let field = |offset: i32, size: i32| {
            let start = cursor + offset.max(0) as usize;
            start.min(len)..(start + size.max(0) as usize).min(len)
        };
        let imm = field(d.imm_offset, d.imm_size);
        let disp = field(d.disp_offset, d.disp_size);
        // A field that lies wholly past the window is not in the pattern.
        r.rel_branch_count += usize::from(d.rel_imm && !imm.is_empty());
        r.rip_rel_count += usize::from(d.rel_disp && !disp.is_empty());
        r.abs_addr_count += usize::from(d.abs_imm && !imm.is_empty()) + usize::from(d.abs_disp && !disp.is_empty());
        // A displacement precedes the immediate, which keeps the list ascending.
        // The host judges the whole value, so all four bytes must be known.
        for (may_be_address, range) in [(d.addr_disp, &disp), (d.addr_imm, &imm)] {
            if may_be_address && !range.is_empty() && range.start + 4 <= bytes.len() {
                r.addr_candidates.push(range.start);
            }
        }
        if d.rel_imm || d.abs_imm {
            r.wildcard_mask[imm].fill(true);
        }
        if d.rel_disp || d.abs_disp {
            r.wildcard_mask[disp].fill(true);
        }
        cursor += d.length as usize;
        r.instruction_count += usize::from(cursor <= len);

        // Checked after this instruction's wildcards are applied, so a
        // terminal `E9 rel32` still gets its target wildcarded.
        if stop_at_terminal && d.terminal {
            if cursor < len {
                r.stopped_at_terminal = true;
                r.length = cursor;
                r.wildcard_mask.truncate(cursor);
                len = cursor;
            }
            break;
        }
    }

    let mut pattern = Vec::with_capacity(len.saturating_mul(3));
    for (i, (&b, &wild)) in bytes[..len].iter().zip(&r.wildcard_mask).enumerate() {
        if i > 0 {
            pattern.push(b' ');
        }
        if wild {
            pattern.extend_from_slice(b"??");
        } else {
            pattern.push(HEX[usize::from(b >> 4)]);
            pattern.push(HEX[usize::from(b & 0xF)]);
        }
    }
    // Only ASCII hex digits, '?' and ' ' were pushed.
    r.pattern = String::from_utf8(pattern).unwrap_or_default();
    r
}

/// C mirror: `DcAobResult` in `include/discrete_core.h`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct DcAobResult {
    pub length: usize,
    pub instruction_count: usize,
    pub rel_branch_count: usize,
    pub rip_rel_count: usize,
    pub abs_addr_count: usize,
    pub addr_candidate_count: usize,
    pub bailed_at: usize,
    pub requested_length: usize,
    pub pattern_len: usize,
    pub decoder_bailed: u8,
    pub stopped_at_terminal: u8,
}

/// Upper bound on `addr_candidates` when `avail` bytes are known: every candidate
/// lies wholly inside them, the shortest instruction with a 4-byte operand is 5
/// bytes, and the only form with two (`C7 /0` with a disp32) is 10.
const fn max_addr_candidates(avail: usize) -> usize {
    avail / 5
}

/// FFI body shared by the `dc_aob_build_pattern*` entry points.
///
/// # Safety
/// As [`dc_aob_build_pattern_mode`]; `candidates_out` may be NULL when
/// `bitness` is 64, which reports none.
#[allow(clippy::too_many_arguments)]
unsafe fn build_pattern_ffi_impl(
    name: &'static str,
    bytes: *const u8,
    len: usize,
    avail: usize,
    stop_at_terminal: i32,
    bitness: u32,
    pattern_out: *mut c_char,
    pattern_cap: usize,
    mask_out: *mut u8,
    mask_cap: usize,
    candidates_out: *mut usize,
    candidates_cap: usize,
    out: *mut DcAobResult,
) -> i32 {
    guard(name, 0, || {
        if out.is_null() {
            return 0;
        }
        // SAFETY: `out` is non-null and writable per the contract.
        unsafe { out.write(DcAobResult::default()) };

        if (bitness != 32 && bitness != 64) || avail < len {
            return 0;
        }

        // The header asks for >= 3*len pattern bytes (one more than the
        // 3*len-1 a full pattern needs) and >= len mask bytes.
        let Some(need) = len.checked_mul(3) else { return 0 };
        if pattern_cap < need || mask_cap < len {
            return 0;
        }
        if (avail > 0 && bytes.is_null()) || (len > 0 && (pattern_out.is_null() || mask_out.is_null())) {
            return 0;
        }
        let need_candidates = if bitness == 32 { max_addr_candidates(avail) } else { 0 };
        if candidates_cap < need_candidates || (need_candidates > 0 && candidates_out.is_null()) {
            return 0;
        }
        // `slice::from_raw_parts` requires avail <= isize::MAX; no real buffer
        // is that large anyway.
        if avail > isize::MAX as usize {
            return 0;
        }
        let input: &[u8] = if avail == 0 {
            &[]
        } else {
            // SAFETY: non-null, `avail` readable bytes per the contract.
            unsafe { std::slice::from_raw_parts(bytes, avail) }
        };

        let r = build_pattern_for_mode(input, len, stop_at_terminal != 0, bitness);

        // pattern.len() <= 3*length - 1 <= pattern_cap; length <= len <= mask_cap.
        let pat = r.pattern.as_bytes();
        if !pat.is_empty() {
            // SAFETY: pattern_out holds pattern_cap >= pat.len() bytes and
            // does not overlap the freshly allocated `pat`.
            unsafe { std::ptr::copy_nonoverlapping(pat.as_ptr(), pattern_out.cast::<u8>(), pat.len()) };
        }
        for (i, &w) in r.wildcard_mask.iter().enumerate() {
            // SAFETY: i < length <= len <= mask_cap.
            unsafe { mask_out.add(i).write(u8::from(w)) };
        }

        for (i, &at) in r.addr_candidates.iter().take(candidates_cap).enumerate() {
            // SAFETY: i < candidates_cap, and the list is empty unless the
            // pointer was checked above.
            unsafe { candidates_out.add(i).write(at) };
        }

        let res = DcAobResult {
            length: r.length,
            instruction_count: r.instruction_count,
            rel_branch_count: r.rel_branch_count,
            rip_rel_count: r.rip_rel_count,
            abs_addr_count: r.abs_addr_count,
            addr_candidate_count: r.addr_candidates.len().min(candidates_cap),
            bailed_at: r.bailed_at,
            requested_length: r.requested_length,
            pattern_len: pat.len(),
            decoder_bailed: u8::from(r.decoder_bailed),
            stopped_at_terminal: u8::from(r.stopped_at_terminal),
        };
        // SAFETY: as above.
        unsafe { out.write(res) };
        1
    })
}

/// `int32_t dc_aob_build_pattern(...)` — see `include/discrete_core.h`.
///
/// Returns 1 on success, 0 when a buffer is too small, a required pointer is
/// NULL, or on an internal panic. `*out` is zeroed before anything else, so
/// every 0 return leaves it zeroed (the panic case included; with `out` NULL
/// there is nothing to zero and the call simply returns 0). `stop_at_terminal`
/// is a C boolean: any non-zero value means true.
///
/// # Safety
/// `bytes` must point to `len` readable bytes (it may be NULL when `len == 0`),
/// `pattern_out` / `mask_out` to `pattern_cap` / `mask_cap` writable bytes,
/// and `out` to a writable `DcAobResult`. `bytes` is a caller-owned buffer
/// (a `Memory::SafeReadBytes` copy), never live game memory.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn dc_aob_build_pattern(
    bytes: *const u8,
    len: usize,
    stop_at_terminal: i32,
    pattern_out: *mut c_char,
    pattern_cap: usize,
    mask_out: *mut u8,
    mask_cap: usize,
    out: *mut DcAobResult,
) -> i32 {
    // SAFETY: forwards caller contract verbatim to the shared helper.
    unsafe {
        build_pattern_ffi_impl(
            "dc_aob_build_pattern",
            bytes, len, len, stop_at_terminal, 64,
            pattern_out, pattern_cap, mask_out, mask_cap,
            std::ptr::null_mut(), 0, out,
        )
    }
}

/// `int32_t dc_aob_build_pattern_mode(...)` — see `include/discrete_core.h`.
///
/// Same as [`dc_aob_build_pattern`] with an explicit ISA mode (`bitness`: 32 or 64)
/// and lookahead: the pattern covers `bytes[0..len)`, and `bytes[len..avail)` is
/// what follows it. Any other `bitness`, or `avail < len`, zeroes `*out` and
/// returns 0.
///
/// In 32-bit mode `candidates_out` receives the ascending byte offsets of the
/// 4-byte operands left literal that may hold an absolute address
/// (`addr_candidate_count` of them); it needs `avail / 5` entries, which always
/// holds the full list, and a smaller capacity returns 0. A candidate begins
/// before `len` and ends at or before `avail`. In 64-bit mode there are none, and
/// it may be NULL with capacity 0.
///
/// # Safety
/// Same pointer and length requirements as [`dc_aob_build_pattern`], with `avail`
/// readable bytes; `candidates_out` must point to `candidates_cap` writable
/// `size_t`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn dc_aob_build_pattern_mode(
    bytes: *const u8,
    len: usize,
    avail: usize,
    stop_at_terminal: i32,
    bitness: u32,
    pattern_out: *mut c_char,
    pattern_cap: usize,
    mask_out: *mut u8,
    mask_cap: usize,
    candidates_out: *mut usize,
    candidates_cap: usize,
    out: *mut DcAobResult,
) -> i32 {
    // SAFETY: forwards caller contract verbatim to the shared helper.
    unsafe {
        build_pattern_ffi_impl(
            "dc_aob_build_pattern_mode",
            bytes, len, avail, stop_at_terminal, bitness,
            pattern_out, pattern_cap, mask_out, mask_cap,
            candidates_out, candidates_cap, out,
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Shorthand: parse "48 89 5C" into bytes.
    fn hx(s: &str) -> Vec<u8> {
        s.split_whitespace().map(|t| u8::from_str_radix(t, 16).unwrap()).collect()
    }

    fn pat(s: &str) -> PatternResult {
        build_pattern(&hx(s), true)
    }

    /// Asserts the pattern equals the input with `??` wherever `expect` has it.
    fn check(input: &str, expect: &str) -> PatternResult {
        let r = pat(input);
        assert_eq!(r.pattern, expect, "input: {input}");
        r
    }

    /// Single instruction, followed by a NOP so we can see where it ended:
    /// asserts the instruction decodes to exactly `len_expected` bytes.
    fn len_of(insn: &str) -> usize {
        let mut b = hx(insn);
        b.push(0x90);
        let r = build_pattern(&b, false);
        assert!(!r.decoder_bailed, "bailed on {insn}: {r:?}");
        assert_eq!(r.instruction_count, 2, "{insn} did not end on a boundary: {r:?}");
        b.len() - 1
    }

    fn bails(insn: &str) {
        let r = pat(insn);
        assert!(r.decoder_bailed, "expected bail on {insn}: {r:?}");
        assert_eq!(r.bailed_at, 0);
        assert_eq!(r.instruction_count, 0);
        assert!(r.wildcard_mask.iter().all(|&w| !w));
    }

    // --- Prologues and terminals ---------------------------------------------

    #[test]
    fn header_example_prologue_with_call() {
        // AobPattern.h shows "48 89 5C 24 ?? E8 ?? ?? ?? ??". The disp8 of a
        // SIB stack operand is NOT wildcarded (only a RIP-relative disp32 is),
        // so the real output keeps it literal; the CALL rel32 is wildcarded.
        let r = check("48 89 5C 24 08 E8 11 22 33 44", "48 89 5C 24 08 E8 ?? ?? ?? ??");
        assert_eq!(r.instruction_count, 2);
        assert_eq!(r.rel_branch_count, 1);
        assert_eq!(r.rip_rel_count, 0);
        assert!(!r.decoder_bailed && !r.stopped_at_terminal);
        assert_eq!(r.length, 10);
    }

    #[test]
    fn terminal_trim_mono_getter() {
        // AobPattern.h: a 24-byte Mono getter asked for 48 bytes must not sign
        // its JIT bookkeeping tail `C3 01 04 01 00 04 02 00 00 …`.
        let getter = "48 83 EC 08 48 89 0C 24 48 8B 05 10 20 30 40 48 8B 40 10 48 83 C4 08 C3";
        let tail = "01 04 01 00 04 02 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00";
        let input = format!("{getter} {tail}");
        assert_eq!(hx(getter).len(), 24);
        assert_eq!(hx(&input).len(), 48);

        let r = pat(&input);
        assert!(r.stopped_at_terminal);
        assert!(!r.decoder_bailed);
        assert_eq!(r.length, 24);
        assert_eq!(r.requested_length, 48);
        assert_eq!(r.wildcard_mask.len(), 24);
        assert_eq!(r.instruction_count, 6);
        assert_eq!(r.rip_rel_count, 1);
        assert_eq!(
            r.pattern,
            "48 83 EC 08 48 89 0C 24 48 8B 05 ?? ?? ?? ?? 48 8B 40 10 48 83 C4 08 C3"
        );

        // Raw-window behaviour: the full 48 bytes; the tail `01 04` decodes
        // as ADD [rsp+rax], eax ... until something bails or the window ends.
        let raw = build_pattern(&hx(&input), false);
        assert_eq!(raw.length, 48);
        assert!(!raw.stopped_at_terminal);
        assert!(raw.pattern.starts_with("48 83 EC 08 48 89 0C 24 48 8B 05 ?? ?? ?? ?? "));
        assert!(raw.pattern.ends_with(" 00 00"));
    }

    #[test]
    fn terminal_e9_keeps_wildcarded_target() {
        // "a terminal `E9 rel32` still needs its target wildcarded".
        let r = check("90 E9 01 02 03 04 CC CC", "90 E9 ?? ?? ?? ??");
        assert!(r.stopped_at_terminal);
        assert_eq!(r.rel_branch_count, 1);
        assert_eq!(r.length, 6);
    }

    #[test]
    fn terminal_at_window_end_is_not_a_trim() {
        let r = check("55 C3", "55 C3");
        assert!(!r.stopped_at_terminal);
        assert_eq!(r.length, 2);
        assert_eq!(r.instruction_count, 2);
    }

    #[test]
    fn group5_ff4_ff5_are_terminal() {
        // JMP [rip+disp32] (FF /4, import thunk) — terminal + RIP-relative.
        let r = check("FF 25 10 20 30 40 CC CC", "FF 25 ?? ?? ?? ??");
        assert!(r.stopped_at_terminal);
        assert_eq!(r.rip_rel_count, 1);
        // JMP rax (FF E0) with REX.
        let r = check("48 FF E0 00 00", "48 FF E0");
        assert!(r.stopped_at_terminal);
        // FF /5 (far JMP m16:32).
        let r = check("FF 28 90", "FF 28");
        assert!(r.stopped_at_terminal);
        // FF /2 (CALL r/m) and FF /6 (PUSH r/m) are not terminal.
        let r = check("FF D0 90", "FF D0 90");
        assert!(!r.stopped_at_terminal);
        assert_eq!(r.instruction_count, 2);
        let r = check("FF 35 01 02 03 04 90", "FF 35 ?? ?? ?? ?? 90");
        assert!(!r.stopped_at_terminal);
        // FE /4 is NOT group 5: no terminal.
        assert!(!pat("FE E0 90").stopped_at_terminal);
    }

    #[test]
    fn every_terminal_opcode() {
        for (insn, n) in
            [("C3", 1), ("C2 08 00", 3), ("CB", 1), ("CA 08 00", 3), ("CF", 1), ("EB 05", 2), ("E9 00 00 00 00", 5)]
        {
            let mut b = hx(insn);
            b.extend_from_slice(&[0xCC, 0xCC]);
            let r = build_pattern(&b, true);
            assert!(r.stopped_at_terminal, "{insn}");
            assert_eq!(r.length, n, "{insn}");
            // stop_at_terminal = false ignores it.
            let r = build_pattern(&b, false);
            assert!(!r.stopped_at_terminal, "{insn}");
            assert_eq!(r.length, b.len(), "{insn}");
            assert_eq!(r.instruction_count, 3, "{insn}");
        }
    }

    #[test]
    fn group3_test_immediate_fixup() {
        // F6 /0 ib, F7 /0 id, F7 /1 id; 0x66 demotes F7's immediate to 2.
        assert_eq!(len_of("F6 C1 7F"), 3);
        assert_eq!(len_of("F6 C9 7F"), 3);
        assert_eq!(len_of("F7 C1 01 02 03 04"), 6);
        assert_eq!(len_of("F7 C9 01 02 03 04"), 6);
        assert_eq!(len_of("66 F7 C1 01 02"), 5);
        // reg 2..7 (NOT/NEG/MUL/IMUL/DIV/IDIV): no immediate.
        for reg in 2u8..8 {
            let m = 0xC0 | (reg << 3);
            assert_eq!(len_of(&format!("F6 {m:02X}")), 2);
            assert_eq!(len_of(&format!("48 F7 {m:02X}")), 3);
        }
        // Group 3 behind 0F is not a group 3 (0F F7 = MASKMOVQ, ModRM only).
        assert_eq!(len_of("0F F7 C1"), 3);
    }

    // --- Lengths per opcode class -------------------------------------------

    #[test]
    fn arithmetic_rows_00_3f() {
        for row in 0u8..8 {
            let base = row * 8;
            for lo in 0u8..8 {
                let op = base | lo;
                // Skip the opcodes that are prefixes or escapes in the prefix loop.
                if matches!(op, 0x0F | 0x26 | 0x2E | 0x36 | 0x3E) {
                    continue;
                }
                let insn = match lo {
                    4 => format!("{op:02X} 11"),
                    5 => format!("{op:02X} 11 22 33 44"),
                    _ => format!("{op:02X} C0"),
                };
                assert_eq!(len_of(&insn), hx(&insn).len(), "{insn}");
            }
        }
        // Remaining 0x06/07/0E/16/17/1E/1F/27/2F/37/3F (invalid in 64-bit)
        // still decode as ModRM forms.
        assert_eq!(len_of("06 C0"), 2);
        assert_eq!(len_of("3F C0"), 2);
    }

    #[test]
    fn push_pop_and_one_byte_ops() {
        for op in (0x50u8..=0x5F).chain(0x90..=0x9F).chain(0xA4..=0xA7).chain(0xAA..=0xAF) {
            assert_eq!(len_of(&format!("{op:02X}")), 1, "{op:02X}");
        }
        for op in [0xC9u8, 0xCC, 0xD7, 0xEC, 0xED, 0xEE, 0xEF, 0xF1, 0xF4, 0xF5, 0xF8, 0xF9, 0xFA, 0xFB, 0xFC, 0xFD] {
            assert_eq!(len_of(&format!("{op:02X}")), 1, "{op:02X}");
        }
        assert_eq!(len_of("41 57"), 2); // push r15
    }

    #[test]
    fn immediates() {
        assert_eq!(len_of("68 01 02 03 04"), 5);
        assert_eq!(len_of("6A 01"), 2);
        assert_eq!(len_of("69 C0 01 02 03 04"), 6);
        assert_eq!(len_of("6B C0 01"), 3);
        assert_eq!(len_of("80 C0 01"), 3);
        assert_eq!(len_of("81 C0 01 02 03 04"), 6);
        assert_eq!(len_of("83 C0 01"), 3);
        assert_eq!(len_of("48 81 EC 00 01 00 00"), 7);
        assert_eq!(len_of("A8 01"), 2);
        assert_eq!(len_of("A9 01 02 03 04"), 5);
        assert_eq!(len_of("B0 01"), 2);
        assert_eq!(len_of("B8 01 02 03 04"), 5);
        assert_eq!(len_of("41 BF 01 02 03 04"), 6); // REX.B without W: imm32
        assert_eq!(len_of("48 B8 01 02 03 04 05 06 07 08"), 10);
        assert_eq!(len_of("49 BF 01 02 03 04 05 06 07 08"), 10);
        assert_eq!(len_of("C0 E0 01"), 3);
        assert_eq!(len_of("C1 E0 01"), 3);
        assert_eq!(len_of("C6 00 01"), 3);
        assert_eq!(len_of("C7 00 01 02 03 04"), 6);
        assert_eq!(len_of("48 C7 44 24 20 01 02 03 04"), 9);
        assert_eq!(len_of("C8 10 00 01"), 4);
        assert_eq!(len_of("CD 2E"), 2);
        assert_eq!(len_of("E4 01"), 2);
        assert_eq!(len_of("E7 01"), 2);
        for op in [0xA0u8, 0xA1, 0xA2, 0xA3] {
            assert_eq!(len_of(&format!("{op:02X} 01 02 03 04 05 06 07 08")), 9);
        }
        // MOV moffs keeps its 8-byte offset under 0x67.
        assert_eq!(len_of("67 A1 01 02 03 04 05 06 07 08"), 10);
    }

    #[test]
    fn operand_size_override() {
        assert_eq!(len_of("66 05 01 02"), 4);
        assert_eq!(len_of("66 68 01 02"), 4);
        assert_eq!(len_of("66 81 C0 01 02"), 5);
        assert_eq!(len_of("66 C7 00 01 02"), 5);
        assert_eq!(len_of("66 B8 01 02"), 4);
        assert_eq!(len_of("66 A9 01 02"), 4);
        // REX.W imm64 is not demoted (it is 8, not 4).
        assert_eq!(len_of("66 48 B8 01 02 03 04 05 06 07 08"), 11);
        // imm8 forms unaffected.
        assert_eq!(len_of("66 83 C0 01"), 4);
        // ENTER's 3-byte immediate unaffected.
        assert_eq!(len_of("66 C8 01 02 03"), 5);
        // Relative branches are never demoted.
        let r = check("66 E8 01 02 03 04 90", "66 E8 ?? ?? ?? ?? 90");
        assert_eq!(r.instruction_count, 2);
        let r = check("66 0F 84 01 02 03 04 90", "66 0F 84 ?? ?? ?? ?? 90");
        assert_eq!(r.instruction_count, 2);
    }

    #[test]
    fn relative_branches_wildcarded() {
        for op in 0x70u8..=0x7F {
            let r = check(&format!("{op:02X} 05 90"), &format!("{op:02X} ?? 90"));
            assert_eq!(r.rel_branch_count, 1);
        }
        for op in 0xE0u8..=0xE3 {
            let r = check(&format!("{op:02X} 05 90"), &format!("{op:02X} ?? 90"));
            assert_eq!(r.rel_branch_count, 1);
        }
        for op2 in 0x80u8..=0x8F {
            let r = check(&format!("0F {op2:02X} 01 02 03 04 90"), &format!("0F {op2:02X} ?? ?? ?? ?? 90"));
            assert_eq!(r.rel_branch_count, 1);
        }
        let r = check("E8 01 02 03 04 E8 05 06 07 08", "E8 ?? ?? ?? ?? E8 ?? ?? ?? ??");
        assert_eq!(r.rel_branch_count, 2);
        assert_eq!(r.instruction_count, 2);
    }

    #[test]
    fn modrm_addressing_forms() {
        // mod 00: plain, SIB, RIP-relative, SIB base=5 disp32 (not wildcarded).
        assert_eq!(len_of("48 8B 00"), 3);
        assert_eq!(len_of("48 8B 04 24"), 4);
        let r = check("48 8B 05 01 02 03 04 90", "48 8B 05 ?? ?? ?? ?? 90");
        assert_eq!(r.rip_rel_count, 1);
        let r = check("48 8B 04 25 01 02 03 04 90", "48 8B 04 25 01 02 03 04 90");
        assert_eq!(r.rip_rel_count, 0);
        assert_eq!(r.instruction_count, 2);
        // mod 01: disp8, with and without SIB.
        assert_eq!(len_of("48 8B 40 10"), 4);
        assert_eq!(len_of("48 8B 44 24 10"), 5);
        // mod 01 SIB base=5 is [rbp+idx+disp8] — no disp32.
        assert_eq!(len_of("48 8B 44 25 10"), 5);
        // mod 10: disp32, with and without SIB; never wildcarded.
        let r = check("48 8B 80 01 02 03 04 90", "48 8B 80 01 02 03 04 90");
        assert_eq!(r.rip_rel_count, 0);
        assert_eq!(len_of("48 8B 84 24 01 02 03 04"), 8);
        // mod 11: register.
        assert_eq!(len_of("48 8B C1"), 3);
        // RIP-relative + immediate: disp then imm.
        let r = check("C7 05 01 02 03 04 AA BB CC DD 90", "C7 05 ?? ?? ?? ?? AA BB CC DD 90");
        assert_eq!(r.rip_rel_count, 1);
        // 0x67 + mod00 rm101 is still wildcarded.
        let r = check("67 8B 05 01 02 03 04 90", "67 8B 05 ?? ?? ?? ?? 90");
        assert_eq!(r.rip_rel_count, 1);
        // LEA rcx, [rip+x].
        check("48 8D 0D 01 02 03 04", "48 8D 0D ?? ?? ?? ??");
        // 0x84..0x8F all ModRM.
        for op in 0x84u8..=0x8F {
            assert_eq!(len_of(&format!("{op:02X} C0")), 2);
        }
        for op in (0xD0u8..=0xD3).chain(0xD8..=0xDF) {
            assert_eq!(len_of(&format!("{op:02X} C0")), 2);
        }
        assert_eq!(len_of("FE C0"), 2);
    }

    #[test]
    fn two_and_three_byte_opcodes() {
        // 0F 71..73 ModRM + imm8.
        for op2 in 0x71u8..=0x73 {
            assert_eq!(len_of(&format!("66 0F {op2:02X} D0 04")), 5);
        }
        // No-operand 0F xx.
        for op2 in [0x05u8, 0x07, 0x09, 0x0B, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0xA0, 0xA1, 0xA2, 0xA8, 0xA9] {
            assert_eq!(len_of(&format!("0F {op2:02X}")), 2, "0F {op2:02X}");
        }
        // SETcc.
        for op2 in 0x90u8..=0x9F {
            assert_eq!(len_of(&format!("0F {op2:02X} C0")), 3);
        }
        for op2 in [0xA4u8, 0xAC, 0xBA, 0x70, 0xC2, 0xC4, 0xC5, 0xC6] {
            assert_eq!(len_of(&format!("0F {op2:02X} C0 01")), 4, "0F {op2:02X}");
        }
        for op2 in [0xA5u8, 0xAD] {
            assert_eq!(len_of(&format!("0F {op2:02X} C0")), 3);
        }
        for op2 in 0xC8u8..=0xCF {
            assert_eq!(len_of(&format!("0F {op2:02X}")), 2);
        }
        // Default: ModRM, no imm (MOVUPS, CMOVcc, MOVZX, 0F 0F, 0F FF ...).
        for op2 in [0x10u8, 0x11, 0x28, 0x40, 0x4F, 0xB6, 0xB7, 0xC0, 0xC1, 0x0F, 0xFF, 0x1F] {
            assert_eq!(len_of(&format!("0F {op2:02X} C0")), 3, "0F {op2:02X}");
        }
        // 0F 1F 44 00 00 — the common 5-byte NOP.
        assert_eq!(len_of("0F 1F 44 00 00"), 5);
        // 0F 38 xx: ModRM only; 0F 3A xx: ModRM + imm8.
        assert_eq!(len_of("66 0F 38 00 C1"), 5);
        assert_eq!(len_of("66 0F 3A 0F C1 08"), 6);
        // RIP-relative inside an SSE op.
        let r = check("F3 0F 10 05 01 02 03 04 90", "F3 0F 10 05 ?? ?? ?? ?? 90");
        assert_eq!(r.rip_rel_count, 1);
    }

    #[test]
    fn prefixes() {
        assert_eq!(len_of("F0 48 0F B1 0A"), 5); // lock cmpxchg
        assert_eq!(len_of("F3 48 AB"), 3); // rep stosq
        assert_eq!(len_of("65 48 8B 04 25 30 00 00 00"), 9); // mov rax, gs:[30]
        assert_eq!(len_of("64 8B 00"), 3);
        assert_eq!(len_of("2E 3E 26 36 90"), 5);
        assert_eq!(len_of("66 66 66 66 66 0F 1F 84 00 00 00 00 00"), 13);
        // Five prefixes consumed; a sixth prefix byte is decoded as an opcode.
        // 0x66 as an opcode is in 0x60..0x6F → unknown.
        bails("66 66 66 66 66 66 90");
        bails("F3 F3 F3 F3 F3 F0 90");
        bails("64 64 64 64 64 65 90");
        // A sixth 0x2E is opcode 0x2E: a ModRM row form.
        assert_eq!(len_of("2E 2E 2E 2E 2E 2E C0"), 7);
        // A sixth 0x67 → unknown opcode (0x60..0x6F).
        bails("67 67 67 67 67 67 90");
        // REX then a legacy prefix: the prefix is the opcode → unknown.
        bails("48 66 90");
        // Two REX bytes: the second is an unknown opcode.
        bails("48 48 89 C0");
    }

    #[test]
    fn unknown_opcodes_bail() {
        for op in [
            0x60u8, 0x61, 0x62, 0x63, 0x6C, 0x6D, 0x6E, 0x6F, 0x82, 0xC4, 0xC5, 0xCE, 0xD4,
            0xD5, 0xD6, 0xEA,
        ] {
            let r = build_pattern(&[op], true);
            assert!(r.decoder_bailed, "{op:02X}");
            assert_eq!(r.pattern, format!("{op:02X}"));
        }
        // Mid-stream bail: the prefix of the window is decoded, the rest is
        // literal, `length` stays the full window.
        let r = check("E8 01 02 03 04 C4 E1 F9 7E C0 E8 01 02 03 04", "E8 ?? ?? ?? ?? C4 E1 F9 7E C0 E8 01 02 03 04");
        assert!(r.decoder_bailed);
        assert_eq!(r.bailed_at, 5);
        assert_eq!(r.instruction_count, 1);
        assert_eq!(r.length, 15);
        // A bail before a terminal means no trim.
        let r = check("62 C3 00", "62 C3 00");
        assert!(!r.stopped_at_terminal);
    }

    /// `window` followed by `rest`, with the pattern over `window` alone.
    fn cut(window: &str, rest: &str, bitness: u32) -> PatternResult {
        let mut b = hx(window);
        let len = b.len();
        b.extend(hx(rest));
        let r = build_pattern_for_mode(&b, len, true, bitness);
        assert_eq!((r.length, r.requested_length), (len, len), "{window} | {rest}");
        r
    }

    #[test]
    fn an_instruction_cut_by_the_window_keeps_its_fields() {
        for (window, rest, expect) in [
            ("48", "8B C1", "48"),                     // REX only
            ("66", "90", "66"),                        // prefix only
            ("0F", "84 01 02 03 04", "0F"),            // escape only
            ("0F 84", "01 02 03 04", "0F 84"),         // no operand byte yet
            ("0F 38", "00 C1", "0F 38"),               // three-byte escape
            ("48 8B", "05 01 02 03 04", "48 8B"),      // missing ModRM
            ("48 8B 04", "25 01 02 03 04", "48 8B 04"), // missing SIB
            ("48 8B 05 01 02", "03 04", "48 8B 05 ?? ??"), // RIP disp32
            ("48 8B 40", "10", "48 8B 40"),
            ("48 8B 80 01", "02 03 04", "48 8B 80 01"), // a field offset
            ("E8 01 02 03", "04", "E8 ?? ?? ??"),
            ("E8 01", "02 03 04", "E8 ??"),
            ("0F 84 01", "02 03 04", "0F 84 ??"),
            ("48 B8 01 02 03 04 05 06 07", "08", "48 B8 01 02 03 04 05 06 07"),
            ("F7 C1 01 02 03", "04", "F7 C1 01 02 03"),
            ("C6 05 01 02 03 04", "05", "C6 05 ?? ?? ?? ??"), // disp whole, imm cut off
        ] {
            // The bytes past the window, some of them, or none: the same answer.
            for known in [rest, &rest[..2], ""] {
                let r = cut(&format!("90 {window}"), known, 64);
                assert_eq!(r.pattern, format!("90 {expect}"), "{window} | {known}");
                assert!(!r.decoder_bailed && !r.stopped_at_terminal, "{window} | {known}");
                assert_eq!(r.instruction_count, 1, "{window} | {known}");
                let fields = usize::from(expect.contains('?'));
                assert_eq!(r.rel_branch_count + r.rip_rel_count, fields, "{window} | {known}");
            }
        }
        // A terminal cut by the window ends nothing.
        assert_eq!(cut("90 E9 01 02", "03 04", 64).pattern, "90 E9 ?? ??");
        // An opcode the decoder does not know is still a bail.
        let r = cut("90 C5", "F8 10 00", 64);
        assert_eq!((r.pattern.as_str(), r.decoder_bailed, r.bailed_at), ("90 C5", true, 1));
    }

    #[test]
    fn the_bytes_past_the_window_change_nothing_else() {
        // Every window of a prologue agrees with the whole on the bytes they share.
        let code = hx("48 83 EC 28 80 3D 01 02 03 04 00 75 13 48 8B 0D 05 06 07 08 E8 09 0A 0B 0C C6 05 0D 0E 0F 10 01 48 83 C4 28 C3");
        let whole = build_pattern(&code, true);
        for len in 0..=code.len() {
            for avail in len..=code.len() {
                let r = build_pattern_for_mode(&code[..avail], len, true, 64);
                assert_eq!(r.wildcard_mask, whole.wildcard_mask[..len], "{len} of {avail}");
                assert!(!r.decoder_bailed);
            }
        }
    }

    #[test]
    fn x86_mode_cut_operands() {
        // Absolute operands are wildcarded; a possible address is reported when
        // all four of its bytes are known, and not judged on part of its value.
        let r = cut("90 A1 01 02", "03 04", 32);
        assert_eq!((r.pattern.as_str(), r.abs_addr_count), ("90 A1 ?? ??", 1));
        let r = cut("90 68 01", "02 03 04", 32);
        assert_eq!((r.pattern.as_str(), r.addr_candidates.as_slice()), ("90 68 01", &[2usize][..]));
        assert!(cut("90 68 01", "02 03", 32).addr_candidates.is_empty());
        assert!(cut("90 68", "01 02 03 04", 32).addr_candidates.is_empty());
        // mov dword ptr [eax + disp32], imm32 with the window ending in the disp32.
        let r = cut("C7 80 01 02", "03 04 05 06 07 08", 32);
        assert_eq!(r.addr_candidates, [2]);
    }

    #[test]
    fn empty_input() {
        let r = build_pattern(&[], true);
        assert_eq!(r, PatternResult::default());
    }

    #[test]
    fn pattern_format() {
        let r = build_pattern(&[0x0A, 0xFF, 0x00], false);
        // 0A FF is OR r8, r/m8 with ModRM FF; 00 is an ADD without its ModRM.
        assert_eq!(r.pattern, "0A FF 00");
        assert!(!r.pattern.ends_with(' '));
    }

    #[test]
    fn real_il2cpp_prologue() {
        // sub rsp,28 / cmp byte [rip+x],0 / jne +x / mov rcx,[rip+x] / call x / ...
        let r = check(
            "48 83 EC 28 80 3D 01 02 03 04 00 75 13 48 8B 0D 05 06 07 08 E8 09 0A 0B 0C C6 05 0D 0E 0F 10 01 48 83 C4 28 C3",
            "48 83 EC 28 80 3D ?? ?? ?? ?? 00 75 ?? 48 8B 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? C6 05 ?? ?? ?? ?? 01 48 83 C4 28 C3",
        );
        assert_eq!(r.instruction_count, 8);
        assert_eq!(r.rel_branch_count, 2);
        assert_eq!(r.rip_rel_count, 3);
        assert!(!r.stopped_at_terminal);
    }

    // --- FFI ------------------------------------------------------------------

    fn call_ffi(input: &[u8], stop: i32, pcap: usize, mcap: usize) -> (i32, DcAobResult, Vec<u8>, Vec<u8>) {
        let mut pbuf = vec![0xEEu8; pcap];
        let mut mbuf = vec![0xEEu8; mcap];
        let mut out = DcAobResult { length: 99, ..Default::default() };
        let ptr = if input.is_empty() { std::ptr::null() } else { input.as_ptr() };
        // SAFETY: buffers sized as passed.
        let rc = unsafe {
            dc_aob_build_pattern(ptr, input.len(), stop, pbuf.as_mut_ptr().cast(), pcap, mbuf.as_mut_ptr(), mcap, &mut out)
        };
        (rc, out, pbuf, mbuf)
    }

    #[test]
    fn ffi_round_trip() {
        let input = hx("48 8B 05 01 02 03 04 C3 CC CC");
        let (rc, out, pbuf, mbuf) = call_ffi(&input, 1, 30, 10);
        assert_eq!(rc, 1);
        let want = build_pattern(&input, true);
        assert_eq!(out.length, 8);
        assert_eq!(out.requested_length, 10);
        assert_eq!(out.stopped_at_terminal, 1);
        assert_eq!(out.decoder_bailed, 0);
        assert_eq!(out.instruction_count, 2);
        assert_eq!(out.rip_rel_count, 1);
        assert_eq!(out.pattern_len, want.pattern.len());
        assert_eq!(&pbuf[..out.pattern_len], want.pattern.as_bytes());
        assert_eq!(&mbuf[..8], &[0, 0, 0, 1, 1, 1, 1, 0]);
        assert_eq!(mbuf[8], 0xEE); // not written past `length`

        // Any non-zero stop flag means true; 0 means raw window.
        let (_, out, ..) = call_ffi(&input, -7, 30, 10);
        assert_eq!(out.length, 8);
        let (_, out, ..) = call_ffi(&input, 0, 30, 10);
        assert_eq!(out.length, 10);
    }

    #[test]
    fn ffi_buffer_checks() {
        let input = hx("90 90");
        let (rc, out, ..) = call_ffi(&input, 1, 5, 2);
        assert_eq!(rc, 0);
        assert_eq!(out, DcAobResult::default());
        let (rc, out, ..) = call_ffi(&input, 1, 6, 1);
        assert_eq!(rc, 0);
        assert_eq!(out, DcAobResult::default());
        let (rc, ..) = call_ffi(&input, 1, 6, 2);
        assert_eq!(rc, 1);
        // Empty input with NULL bytes / zero caps.
        let mut out = DcAobResult { length: 5, ..Default::default() };
        // SAFETY: len 0, nothing is read or written except *out.
        let rc = unsafe {
            dc_aob_build_pattern(std::ptr::null(), 0, 1, std::ptr::null_mut(), 0, std::ptr::null_mut(), 0, &mut out)
        };
        assert_eq!(rc, 1);
        assert_eq!(out, DcAobResult::default());
        // NULL bytes with len > 0, NULL out.
        let mut p = [0u8; 6];
        let mut m = [0u8; 2];
        // SAFETY: bytes NULL is rejected before any read.
        let rc = unsafe {
            dc_aob_build_pattern(std::ptr::null(), 2, 1, p.as_mut_ptr().cast(), 6, m.as_mut_ptr(), 2, &mut out)
        };
        assert_eq!(rc, 0);
        // SAFETY: out NULL is rejected first.
        let rc = unsafe {
            dc_aob_build_pattern(input.as_ptr(), 2, 1, p.as_mut_ptr().cast(), 6, m.as_mut_ptr(), 2, std::ptr::null_mut())
        };
        assert_eq!(rc, 0);
        // 3*len overflow.
        // SAFETY: rejected before any read.
        let rc = unsafe {
            dc_aob_build_pattern(input.as_ptr(), usize::MAX, 1, p.as_mut_ptr().cast(), usize::MAX, m.as_mut_ptr(), usize::MAX, &mut out)
        };
        assert_eq!(rc, 0);
    }

    #[test]
    fn dc_aob_result_layout() {
        // size_t x9 + 2 bytes, padded to pointer alignment.
        let w = std::mem::size_of::<usize>();
        assert_eq!(std::mem::size_of::<DcAobResult>(), 10 * w);
        assert_eq!(std::mem::offset_of!(DcAobResult, pattern_len), 8 * w);
        assert_eq!(std::mem::offset_of!(DcAobResult, decoder_bailed), 9 * w);
        assert_eq!(std::mem::offset_of!(DcAobResult, stopped_at_terminal), 9 * w + 1);
    }

    /// Exhaustive-ish robustness: every 1-, 2- and 3-byte window decodes
    /// without panicking, keeps its invariants, and the FFI agrees with the
    /// pure function.
    #[test]
    fn invariants_small_windows() {
        let mut buf = Vec::new();
        for a in 0u16..256 {
            for b in (0u16..256).step_by(7) {
                for c in [0u8, 0x05, 0x25, 0x44, 0xC0, 0xFF] {
                    buf.clear();
                    buf.extend_from_slice(&[a as u8, b as u8, c, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66]);
                    for n in 0..=buf.len() {
                        for stop in [false, true] {
                            let r = build_pattern(&buf[..n], stop);
                            assert!(r.length <= n);
                            assert_eq!(r.wildcard_mask.len(), r.length);
                            assert_eq!(r.requested_length, n);
                            let expect_len = if r.length == 0 { 0 } else { 3 * r.length - 1 };
                            assert_eq!(r.pattern.len(), expect_len);
                            if r.stopped_at_terminal {
                                assert!(stop && r.length < n && !r.decoder_bailed);
                            }
                        }
                    }
                }
            }
        }
    }

    // --- 32-bit x86 ISA mode --------------------------------------------------

    #[test]
    fn x86_mode_inc_dec_are_1byte_opcodes_not_rex() {
        // `inc eax; dec eax; call rel32; ret` — in 64-bit mode `40 48` bails
        // as a second REX byte; in 32-bit mode both are valid 1-byte opcodes.
        let b = hx("40 48 E8 11 22 33 44 C3");
        let r32 = build_pattern_for_mode(&b, b.len(), true, 32);
        assert!(!r32.decoder_bailed, "{r32:?}");
        assert_eq!(r32.instruction_count, 4);
        assert_eq!(r32.rel_branch_count, 1);
        assert_eq!(r32.pattern, "40 48 E8 ?? ?? ?? ?? C3");

        let r64 = build_pattern_for_mode(&b, b.len(), true, 64);
        assert!(r64.decoder_bailed);
        assert_eq!(r64.bailed_at, 0);
    }

    #[test]
    fn x86_mode_moffs_is_4_bytes_and_wildcarded() {
        // `mov eax, [0x12345678]; mov [0x30201000], eax; mov ax, [0x11223344]; ret`
        // In 64-bit mode `A1` eats 8 bytes and corrupts the next instruction.
        // Note 0x66 + A1 changes data width (AX), NOT the 4-byte moffs32 width.
        let b = hx("A1 78 56 34 12 A3 00 10 20 30 66 A1 44 33 22 11 C3");
        let r = build_pattern_for_mode(&b, b.len(), true, 32);
        assert!(!r.decoder_bailed, "{r:?}");
        assert_eq!(r.instruction_count, 4);
        assert_eq!((r.rip_rel_count, r.abs_addr_count), (0, 3));
        assert!(r.addr_candidates.is_empty());
        assert_eq!(r.pattern, "A1 ?? ?? ?? ?? A3 ?? ?? ?? ?? 66 A1 ?? ?? ?? ?? C3");
    }

    #[test]
    fn x86_mode_modrm_disp32_and_sib_base5_wildcarded() {
        // `mov eax, [0x12345678]; jmp dword ptr [eax*4 + 0x40302010]`
        let b = hx("8B 05 78 56 34 12 FF 24 85 10 20 30 40 90 90");
        let r = build_pattern_for_mode(&b, b.len(), true, 32);
        assert!(!r.decoder_bailed, "{r:?}");
        assert!(r.stopped_at_terminal);
        assert_eq!(r.instruction_count, 2);
        assert_eq!((r.rip_rel_count, r.abs_addr_count), (0, 2));
        assert_eq!(r.pattern, "8B 05 ?? ?? ?? ?? FF 24 85 ?? ?? ?? ??");
    }

    #[test]
    fn x86_mode_mono_jit_prologue_and_32bit_opcodes() {
        // Typical 32-bit Mono JIT prologue with `inc eax`, `mov eax, [static]`,
        // `call rel32`, `ret`, followed by trailing padding.
        let b = hx("55 8B EC 53 56 57 83 EC 18 40 A1 10 20 30 40 E8 01 02 03 04 C3 90 90");
        let r = build_pattern_for_mode(&b, b.len(), true, 32);
        assert!(!r.decoder_bailed, "{r:?}");
        assert!(r.stopped_at_terminal);
        assert_eq!(r.length, 21);
        assert_eq!(r.requested_length, 23);
        assert_eq!(r.rel_branch_count, 1);
        assert_eq!((r.rip_rel_count, r.abs_addr_count), (0, 1));
        assert_eq!(
            r.pattern,
            "55 8B EC 53 56 57 83 EC 18 40 A1 ?? ?? ?? ?? E8 ?? ?? ?? ?? C3"
        );

        // PUSHAD (0x60), Group-1 alias 0x82, POPAD (0x61), RET.
        let b2 = hx("60 82 45 08 01 61 C3");
        let r2 = build_pattern_for_mode(&b2, b2.len(), true, 32);
        assert!(!r2.decoder_bailed, "{r2:?}");
        assert_eq!(r2.instruction_count, 4);
    }

    #[test]
    fn ffi_build_pattern_mode_validates_bitness_and_matches_rust() {
        let input = hx("40 A1 78 56 34 12 C3");
        let mut pat_buf = vec![0u8; input.len() * 3];
        let mut mask_buf = vec![0u8; input.len()];
        let mut cand_buf = vec![0usize; input.len() / 5];
        let n = input.len();
        let mut out = DcAobResult::default();

        // Invalid bitness (16) -> returns 0 and zeroes *out.
        out.length = 99;
        // SAFETY: buffers sized per contract.
        let rc_bad = unsafe {
            dc_aob_build_pattern_mode(
                input.as_ptr(), n, n, 1, 16,
                pat_buf.as_mut_ptr().cast(), pat_buf.len(),
                mask_buf.as_mut_ptr(), mask_buf.len(),
                cand_buf.as_mut_ptr(), cand_buf.len(), &mut out,
            )
        };
        assert_eq!(rc_bad, 0);
        assert_eq!(out, DcAobResult::default());

        // Valid 32-bit mode -> succeeds and wildcards A1's 4-byte moffs32.
        // SAFETY: buffers sized per contract.
        let rc32 = unsafe {
            dc_aob_build_pattern_mode(
                input.as_ptr(), n, n, 1, 32,
                pat_buf.as_mut_ptr().cast(), pat_buf.len(),
                mask_buf.as_mut_ptr(), mask_buf.len(),
                cand_buf.as_mut_ptr(), cand_buf.len(), &mut out,
            )
        };
        assert_eq!(rc32, 1);
        assert_eq!(out.decoder_bailed, 0);
        assert_eq!(out.instruction_count, 3);
        assert_eq!((out.rip_rel_count, out.abs_addr_count, out.addr_candidate_count), (0, 1, 0));
        let pat_str = std::str::from_utf8(&pat_buf[..out.pattern_len]).unwrap();
        assert_eq!(pat_str, "40 A1 ?? ?? ?? ?? C3");
    }

    #[test]
    fn x86_mode_reports_operands_that_may_be_addresses() {
        // push imm32; call rel32: the imm32 stays literal, its position is
        // reported for the host to judge.
        let b = hx("55 8B EC 68 10 20 30 04 E8 01 02 03 04");
        let r = build_pattern_for_mode(&b, b.len(), true, 32);
        assert_eq!(r.pattern, "55 8B EC 68 10 20 30 04 E8 ?? ?? ?? ??");
        assert_eq!(r.addr_candidates, [4]);

        let candidates = |insn: &str| {
            let mut b = hx(insn);
            b.push(0x90);
            let r = build_pattern_for_mode(&b, b.len(), false, 32);
            assert!(!r.decoder_bailed, "{insn}");
            assert_eq!(r.instruction_count, 2, "{insn} did not end on a boundary");
            r.addr_candidates
        };
        assert_eq!(candidates("68 10 20 30 04"), [1]);
        for op in 0xB8u8..=0xBF {
            assert_eq!(candidates(&format!("{op:02X} 10 20 30 04")), [1]);
        }
        assert_eq!(candidates("C7 02 10 20 30 04"), [2]); // mov [edx], imm32
        assert_eq!(candidates("C7 45 F8 10 20 30 04"), [3]); // mov [ebp-8], imm32
        assert_eq!(candidates("C7 05 01 02 03 04 10 20 30 04"), [6]); // abs disp is wildcarded
        assert_eq!(candidates("C7 80 01 02 03 04 10 20 30 04"), [2, 6]);
        for (op, name) in [("05", "add"), ("2D", "sub"), ("3D", "cmp")] {
            assert_eq!(candidates(&format!("{op} 10 20 30 04")), [1], "{name} eax");
        }
        for (modrm, name) in [("C0", "add"), ("E8", "sub"), ("38", "cmp [eax]")] {
            assert_eq!(candidates(&format!("81 {modrm} 10 20 30 04")), [2], "{name}");
        }
        assert_eq!(candidates("8B 81 10 20 30 04"), [2]); // mov eax, [ecx+disp32]
        assert_eq!(candidates("8B 84 88 10 20 30 04"), [3]); // mov eax, [eax+ecx*4+disp32]

        // Masks, factors, 16-bit and 8-bit immediates, and plain displacements
        // never qualify.
        for insn in [
            "25 10 20 30 04",
            "0D 10 20 30 04",
            "35 10 20 30 04",
            "A9 10 20 30 04",
            "F7 C1 10 20 30 04",
            "69 C0 10 20 30 04",
            "81 E1 10 20 30 04",
            "81 C9 10 20 30 04",
            "81 F1 10 20 30 04",
            "66 68 10 20",
            "66 B8 10 20",
            "6A 10",
            "8B 45 10",
            "E8 10 20 30 04",
            "A1 10 20 30 04",
            "8B 05 10 20 30 04",
        ] {
            assert!(candidates(insn).is_empty(), "{insn}");
        }

        // Nothing past the terminal, and nothing from a truncated operand.
        let r = build_pattern_for_mode(&hx("C3 68 10 20 30 04"), 6, true, 32);
        assert!(r.addr_candidates.is_empty());
        let r = build_pattern_for_mode(&hx("90 68 10 20 30"), 5, true, 32);
        assert!(!r.decoder_bailed && r.addr_candidates.is_empty());
        // 64-bit mode reports none.
        assert!(build_pattern_for_mode(&b, b.len(), true, 64).addr_candidates.is_empty());
    }

    #[test]
    fn ffi_mode_returns_candidate_positions() {
        // Two candidates in the 10-byte `C7 /0` form: the capacity bound is tight.
        let input = hx("C7 80 01 02 03 04 10 20 30 04");
        let mut pat_buf = vec![0u8; input.len() * 3];
        let mut mask_buf = vec![0u8; input.len()];
        let mut cand_buf = vec![usize::MAX; max_addr_candidates(input.len()) + 1];
        let mut out = DcAobResult::default();
        let n = input.len();
        let mut call = |len: usize, avail: usize, bitness: u32, cands: *mut usize, cap: usize, out: &mut DcAobResult| {
            // SAFETY: buffers sized as passed; `avail` is at most the input.
            unsafe {
                dc_aob_build_pattern_mode(
                    input.as_ptr(), len, avail, 1, bitness,
                    pat_buf.as_mut_ptr().cast(), pat_buf.len(),
                    mask_buf.as_mut_ptr(), mask_buf.len(),
                    cands, cap, out,
                )
            }
        };
        assert_eq!(call(n, n, 32, cand_buf.as_mut_ptr(), 2, &mut out), 1);
        assert_eq!(out.addr_candidate_count, 2);
        // A window that ends in the second operand reports it from the lookahead.
        assert_eq!(call(7, n, 32, cand_buf.as_mut_ptr(), 2, &mut out), 1);
        assert_eq!((out.length, out.requested_length, out.addr_candidate_count), (7, 7, 2));
        assert_eq!(call(7, 7, 32, cand_buf.as_mut_ptr(), 1, &mut out), 1);
        assert_eq!(out.addr_candidate_count, 1);
        // Less known than the window is long is refused.
        assert_eq!(call(n, n - 1, 32, cand_buf.as_mut_ptr(), 2, &mut out), 0);
        assert_eq!(out, DcAobResult::default());
        // Too small or NULL is refused, with *out zeroed.
        out.length = 99;
        let mut small = [0usize; 1];
        assert_eq!(call(n, n, 32, small.as_mut_ptr(), 1, &mut out), 0);
        assert_eq!(call(7, n, 32, small.as_mut_ptr(), 1, &mut out), 0);
        assert_eq!(out, DcAobResult::default());
        assert_eq!(call(n, n, 32, std::ptr::null_mut(), 2, &mut out), 0);
        // 64-bit mode needs no buffer.
        assert_eq!(call(n, n, 64, std::ptr::null_mut(), 0, &mut out), 1);
        assert_eq!(out.addr_candidate_count, 0);
        assert_eq!(cand_buf, [2, 6, usize::MAX]);
    }

    #[test]
    fn invariants_small_windows_x86() {
        let mut buf = Vec::new();
        for a in 0u16..256 {
            for b in (0u16..256).step_by(11) {
                for c in [0u8, 0x05, 0x24, 0x45, 0xC0, 0xFF] {
                    buf.clear();
                    buf.extend_from_slice(&[a as u8, b as u8, c, 0x11, 0x22, 0x33, 0x44, 0x55]);
                    for n in 0..=buf.len() {
                        for stop in [false, true] {
                            // With and without the bytes past the window.
                            let known = &buf[..if (n + usize::from(c)) % 2 == 0 { n } else { buf.len() }];
                            let r = build_pattern_for_mode(known, n, stop, 32);
                            assert!(r.length <= n);
                            assert!(r.addr_candidates.len() <= max_addr_candidates(known.len()));
                            assert!(r.addr_candidates.is_sorted());
                            assert!(r.addr_candidates.iter().all(|&at| {
                                at < r.length
                                    && at + 4 <= known.len()
                                    && r.wildcard_mask[at..r.length.min(at + 4)].iter().all(|&w| !w)
                            }));
                            assert_eq!(r.wildcard_mask.len(), r.length);
                            assert_eq!(r.requested_length, n);
                            let expect_len = if r.length == 0 { 0 } else { 3 * r.length - 1 };
                            assert_eq!(r.pattern.len(), expect_len);
                            if r.stopped_at_terminal {
                                assert!(stop && r.length < n && !r.decoder_bailed);
                            }
                        }
                    }
                }
            }
        }
    }
}
