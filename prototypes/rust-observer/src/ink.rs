use crate::notice::{Notice, Theme};
use std::{io, ptr::null_mut};
use windows_sys::{
    Win32::{
        Foundation::{HWND, POINT, SIZE},
        Graphics::Gdi::*,
        UI::WindowsAndMessaging::*,
    },
    core::w,
};

// 每条弹幕只有一张预乘透明位图。文字仅栅格化一次，窗口移动不重新排版。
pub struct Ink {
    dc: HDC,
    bitmap: HBITMAP,
    pub size: SIZE,
}

impl Ink {
    pub fn paint(event: Notice, px: i32, theme: Theme, preview: bool) -> io::Result<Self> {
        let (seal, text) = event.label();
        let label = if preview {
            format!("{text} 〔预览〕")
        } else {
            text.to_owned()
        };
        let chars: Vec<_> = label.encode_utf16().collect();
        let glyph: Vec<_> = seal.encode_utf16().collect();
        let dc = unsafe { CreateCompatibleDC(null_mut()) };
        if dc.is_null() {
            return Err(io::Error::last_os_error());
        }
        let mut ink = Self {
            dc,
            bitmap: null_mut(),
            size: SIZE::default(),
        };
        let font = Font::new(dc, px, w!("Microsoft YaHei UI"))?;
        let mut extent = SIZE::default();
        unsafe {
            if GetTextExtentPoint32W(dc, chars.as_ptr(), chars.len() as i32, &mut extent) == 0 {
                return Err(io::Error::last_os_error());
            }
        }
        let (width, height) = (extent.cx + px * 5, px * 2);
        ink.size = SIZE {
            cx: width,
            cy: height,
        };
        let info = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: width,
                biHeight: -height,
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB,
                ..Default::default()
            },
            ..Default::default()
        };
        let mut bits = null_mut();
        unsafe {
            ink.bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &mut bits, null_mut(), 0);
            if ink.bitmap.is_null() || SelectObject(dc, ink.bitmap).is_null() {
                return Err(io::Error::last_os_error());
            }
            // 先在黑底生成灰度字模，不将 ClearType 的彩边带进透明通道。
            std::ptr::write_bytes(bits.cast::<u32>(), 0, (width * height) as usize);
            SetBkMode(dc, TRANSPARENT as i32);
            SetTextColor(dc, 0x00ffffff);
            if TextOutW(
                dc,
                px * 5 / 2,
                (height - extent.cy) / 2,
                chars.as_ptr(),
                chars.len() as i32,
            ) == 0
            {
                return Err(io::Error::last_os_error());
            }
            drop(font);
            let _seal = Font::new(dc, px, w!("KaiTi"))?;
            if GetTextExtentPoint32W(dc, glyph.as_ptr(), glyph.len() as i32, &mut extent) == 0
                || TextOutW(
                    dc,
                    px * 3 / 2 - extent.cx / 2,
                    (height - extent.cy) / 2,
                    glyph.as_ptr(),
                    glyph.len() as i32,
                ) == 0
                || GdiFlush() == 0
            {
                return Err(io::Error::last_os_error());
            }
            tint(
                std::slice::from_raw_parts_mut(bits.cast(), (width * height) as usize),
                width,
                px,
                theme,
            );
        }
        Ok(ink)
    }

    pub fn show(&self, hwnd: HWND, pos: POINT, opacity: u8) -> io::Result<()> {
        let blend = BLENDFUNCTION {
            BlendOp: AC_SRC_OVER as u8,
            BlendFlags: 0,
            SourceConstantAlpha: opacity,
            AlphaFormat: AC_SRC_ALPHA as u8,
        };
        let ok = unsafe {
            UpdateLayeredWindow(
                hwnd,
                null_mut(),
                &pos,
                &self.size,
                self.dc,
                &POINT::default(),
                0,
                &blend,
                ULW_ALPHA,
            )
        };
        if ok == 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(())
    }
}

impl Drop for Ink {
    fn drop(&mut self) {
        unsafe {
            DeleteDC(self.dc);
            if !self.bitmap.is_null() {
                DeleteObject(self.bitmap);
            }
        }
    }
}

struct Font(HDC, HGDIOBJ, HFONT);
impl Font {
    fn new(dc: HDC, px: i32, face: *const u16) -> io::Result<Self> {
        let font = unsafe {
            CreateFontW(
                -px,
                0,
                0,
                0,
                FW_SEMIBOLD as i32,
                0,
                0,
                0,
                DEFAULT_CHARSET as u32,
                0,
                0,
                ANTIALIASED_QUALITY as u32,
                0,
                face,
            )
        };
        if font.is_null() {
            return Err(io::Error::last_os_error());
        }
        let old = unsafe { SelectObject(dc, font) };
        if old.is_null() {
            unsafe {
                DeleteObject(font);
            }
            return Err(io::Error::other("无法选择弹幕字体"));
        }
        Ok(Self(dc, old, font))
    }
}
impl Drop for Font {
    fn drop(&mut self) {
        unsafe {
            SelectObject(self.0, self.1);
            DeleteObject(self.2);
        }
    }
}

fn tint(pixels: &mut [u32], width: i32, px: i32, theme: Theme) {
    let (paper, ink) = ([240., 237., 228.], [21., 32., 30.]);
    let (wash, letter) = if theme == Theme::Night {
        (ink, paper)
    } else {
        (paper, ink)
    };
    for (index, pixel) in pixels.iter_mut().enumerate() {
        let x = index as i32 % width;
        let y = index as i32 / width;
        let mask = (*pixel & 255) as f32 / 255.;
        let u = x as f32 / px as f32;
        let v = y as f32 / px as f32 - 1.;
        let end = (width - x) as f32 / px as f32;
        // 笔触收尾、宣纸颗粒与细朱印边。中心文字区保留对比度。
        let grain = ((x * 13 + y * 97 + x * y * 7) % 53) as f32 / 53.;
        let edge = (0.89 - v.abs() + 0.025 * (u * 5. + v).sin() + 0.04 * grain) * 6.;
        let feather =
            (u - 0.16 - v * v * 0.55).min(end * 0.55 - v * v * 0.56 + (0.06 * (v * 88.).sin()));
        let seal = (u - 1.5).abs().max(v.abs());
        let (bg, fg, a) = if seal < 0.67 {
            let red = if (0.54..0.58).contains(&seal) {
                [239., 196., 170.]
            } else {
                [175., 55., 40.]
            };
            (red, [255., 249., 233.], 0.99)
        } else {
            (
                wash,
                letter,
                edge.clamp(0., 1.) * feather.clamp(0., 1.) * (0.86 + 0.06 * grain),
            )
        };
        let base = a * (1. - mask);
        let channel = |c: usize| (fg[c] * mask + bg[c] * base).round() as u32;
        *pixel = (((base + mask) * 255.).round() as u32) << 24
            | channel(0) << 16
            | channel(1) << 8
            | channel(2);
    }
}
