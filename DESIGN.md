# Game-- (游戏减减) v3.0 — Apple iOS 27 / macOS 27 Liquid Glass Design System

Grounded in Apple's iOS 27 / macOS 27 Liquid Glass design principles, adapted for WPF `RenderMode.SoftwareOnly` so the entire management UI runs at **0.0 MB Dedicated GPU VRAM** even when open on a 4K display.

## 1. Core Design Pillars
- **Dual-Edge Optical Liquid Glass**: Floating glass chrome pairs a subtle darkened outer contour with a crisp top-left specular inner rim (`LinearGradientBrush`), staying translucent and clean without heavy gray slabs.
- **User-Controllable Glass Clarity (`Clear` ↔ `Tinted`)**: Switch between ultra-clear optical glass (`通透`, default) and higher-contrast frosted glass (`柔雾`) across both Light and Dark themes with a smooth crossfade transition.
- **Edge-to-Edge Sidebar + Squircle Icons**: Six colorful 24×24 Apple-style squircle icons paired with a gliding hover lens, velocity-stretching active pill, and vertical scrub interaction.
- **Interruptible Harmonic Spring Physics (`src/LiquidGlassInteraction.cs`)**:
  - Real-time damped harmonic spring engine that sleeps at 0% CPU when idle.
  - Press-hold crystal elongation & 1:1 horizontal drag with rubber-band resistance on toggles and segmented pills.
  - Cursor-tracking subtle optical caustic sheen on cards.
  - Inertial smooth scrolling with top/bottom rubber-band overscroll bounce.
- **Concentric Geometry (`R_outer = R_inner + padding`)**:
  - Grouped cards: `20px`
  - Inner metric wells & rows: `13px`
  - App icon squircle: `11px` (38×38) / `7px` (24×24 nav icons)
  - Buttons, toolbars, segmented controls, search inputs, switches, badges: true full capsule
  - Dynamic Island banner (`ModeBannerWindow`, `28px`) & compact HUD pill (`MiniHudWindow`, `18px`)

## 2. Color Tokens
| Token | Light (Default) | Dark |
|---|---|---|
| Grouped Canvas (`BrushCanvas`) | `#F2F2F7` | `#0B0B0F` |
| Sidebar (`BrushSidebar`) | `#F7F7FB` (Clear) / `#DCE0EB` (Tinted) | `#141418` |
| Card Surface (`BrushSurface`) | `#FFFFFF` | `#1C1C1E` |
| Metric Well (`BrushWell`) | `#EBEBF0` | `#2C2C2E` |
| Hairline Separator (`BrushSeparator`) | `#1A000000` | `#24FFFFFF` |
| Primary Label (`BrushTextPrimary`) | `#111114` | `#FFFFFF` |
| Secondary Label (`BrushTextSecondary`) | `#5A5A60` | `#AEAEB2` |
| Muted Label (`BrushTextMuted`) | `#8E8E93` | `#7C7C82` |
| System Blue (`BrushCobalt`) | `#0088FF` | `#0091FF` |
| System Red / PS5 (`BrushVermilion`) | `#FF383C` | `#FF4245` |
| System Green (`BrushEmerald`) | `#34C759` | `#30D158` |
| System Orange (`BrushAmber`) | `#FF8D28` | `#FF9230` |
| System Indigo (`BrushIndigo`) | `#6155F5` | `#6D7CFF` |

## 3. Typography
- Display sans stack (`SF Pro Display, Source Han Sans SC, HarmonyOS Sans SC, Microsoft YaHei UI, Segoe UI Variable Display`) paired with tabular monospace (`Cascadia Mono`, `Typography.NumeralAlignment="Tabular"`) for all live counters so digits never jitter.
