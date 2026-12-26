"""重新生成 PeakCan Host 品牌资源（SVG 母版 / 分尺寸 PNG / 多帧 ICO / banner / OG card）。

用法：
    python scripts/build-brand-assets.py                  # 写入 src/PeakCan.Host.App/Assets + docs
    python scripts/build-brand-assets.py --out .tmp/brand # 只出预览，不动仓库资源

相比 v3.48.2 手工产物的修正：
1. ICO 必须是多帧的。旧 peakcan-host-logo.ico 只有 1 帧 16x16（734 字节），
   任务栏 / 资源管理器全靠系统拉伸放大，所以任何尺寸都发虚。这里输出 9 帧。
2. 去掉外框。旧的橙色圆角方框在 16px 下只有 0.6px 线宽，抗锯齿后糊成一层脏棕色，
   还吃掉四周约 4px——标记本身只剩 8px 见方。改成满铺底板，标记面积翻倍。
3. 按设备像素排几何，不是把 1024 母版等比缩小。16px 下 1 个设备像素等于 64 个
   母版单位，等比缩放必然把线宽压到亚像素。
4. 波形是 CAN 语义：隐性高电平总线 + 中间一段显性脉冲 + 橙色 ACK 节点。
   旧版的衰减振荡在任何尺寸都更像心电图而不是总线。
"""
from __future__ import annotations

import argparse
import io
import struct
from dataclasses import dataclass
from pathlib import Path

import cairosvg
from PIL import Image, ImageDraw, ImageFont

REPO = Path(__file__).resolve().parents[1]
ASSETS = REPO / "src" / "PeakCan.Host.App" / "Assets"
DOCS = REPO / "docs"

# 品牌色：深海军蓝底 + 信号青总线 + PEAK 橙节点
NAVY_TOP = "#1E2B4A"
NAVY_BOTTOM = "#0B1122"
ORANGE_LIGHT = "#FFB44A"
ORANGE_DARK = "#E87900"
CYAN_DARK = "#12C3CE"
CYAN_LIGHT = "#72E6EC"
# 底板描边：深蓝底板在深色任务栏（#202020 一带）上对比度只有 ~1.0，整块会"消失"。
# 一圈半透明浅描边保证两种主题下底板轮廓都读得出来，且不需要改底色。
RIM_COLOR = "#9FB4DA"
RIM_OPACITY = 0.55
# MAUI 侧底色：MauiIcon / MauiSplashScreen 的 Color 属性用它，必须和 appicon.svg 一致
MAUI_BACKGROUND = "#131C33"

# 任务栏 100%..400% 缩放下 Windows 实际会取用的尺寸
ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)
PNG_SIZES = (16, 32, 48, 64, 128, 180, 256, 512, 1024)

# (电平, 位宽)：R = 隐性（高电平），D = 显性（低电平）。
# 位宽必须不等宽——等宽方波在任何尺寸都会被读成字母 "U" / "0"，而不是数据流。
# 比特数随尺寸递增：16px 内部只有 11px 可用，两个脉冲就会熔成色块。
Run = tuple[str, int]
# 单脉冲：极小尺寸唯一能读清的结构。脉冲刻意偏左（2:3），避免对称形状被读成 "U"。
_P_PULSE: tuple[Run, ...] = (("R", 2), ("D", 2), ("R", 3))
# 双脉冲：窄-宽不对称，脉冲间距只有 1 位，靠 _assert_legible 守住可分辨的下限。
_P_TWIN: tuple[Run, ...] = (("R", 2), ("D", 1), ("R", 1), ("D", 3), ("R", 2))

# 最小可分辨比例：窄段（1 位）像素宽 / 线宽。低于 1.4 相邻竖线会抗锯齿熔成色块。
_MIN_UNIT_RATIO = 1.4


@dataclass(frozen=True)
class Geometry:
    """某一边长（设备像素）下的图标几何，单位即设备像素。"""

    px: int
    tile_rx: float
    stroke: float
    bits: tuple[Run, ...]
    x0: float
    x1: float
    high_y: float
    low_y: float
    terminals: bool      # 总线两端青色终端点
    glow: float
    highlight: bool
    cut: float           # 折线拐角倒角半径


# 小尺寸逐档手调。16px 下 1 个设备像素等于 64 个母版单位，公式外推出来的线宽和
# 振幅必然落在亚像素上，所以这几档的坐标全部手工对齐到整 / 半像素。
_SMALL: dict[int, dict[str, object]] = {
    16: dict(x0=2.5, x1=13.5, high=5.0, low=10.5, stroke=1.5, bits=_P_PULSE, rx=3.5, cut=0.0),
    20: dict(x0=3.0, x1=17.0, high=6.0, low=13.5, stroke=2.0, bits=_P_PULSE, rx=4.5, cut=0.0),
    24: dict(x0=3.0, x1=21.0, high=7.0, low=16.5, stroke=2.0, bits=_P_PULSE, rx=5.0, cut=0.0),
    32: dict(x0=3.0, x1=29.0, high=10.0, low=22.0, stroke=1.75, bits=_P_TWIN, rx=7.0, cut=0.0),
    40: dict(x0=4.0, x1=36.0, high=12.5, low=27.5, stroke=2.0, bits=_P_TWIN, rx=9.0, cut=0.0),
}


def geometry_for(px: int) -> Geometry:
    small = _SMALL.get(px)
    if small is not None:
        geo = Geometry(
            px=px,
            tile_rx=float(small["rx"]),
            stroke=float(small["stroke"]),
            bits=small["bits"],  # type: ignore[arg-type]
            x0=float(small["x0"]),
            x1=float(small["x1"]),
            high_y=float(small["high"]),
            low_y=float(small["low"]),
            terminals=False,
            glow=0.0,
            highlight=False,
            cut=float(small["cut"]),
        )
        _assert_legible(geo)
        return geo

    bits = _P_TWIN
    margin = px * 0.10
    unit = (px - 2 * margin) / sum(width for _, width in bits)
    center = px / 2
    amplitude = px * 0.19
    geo = Geometry(
        px=px,
        tile_rx=px * 0.22,
        stroke=min(px * 0.048, unit / _MIN_UNIT_RATIO),
        bits=bits,
        x0=margin,
        x1=px - margin,
        high_y=center - amplitude,
        low_y=center + amplitude,
        terminals=px >= 48,
        glow=0.26 if px >= 128 else 0.0,
        highlight=px >= 128,
        cut=min(unit * 0.30, px * 0.05),
    )
    _assert_legible(geo)
    return geo


def _assert_legible(geo: Geometry) -> None:
    """守住“窄段像素宽 >= 线宽 * 比例”这条不变量。

    这条被破坏过一次：线宽 20px、比特宽 18.7px 时，相邻竖线在抗锯齿后熔成实心色块，
    大尺寸图标直接读不出波形。改几何参数时让这个断言失败，而不是等肉眼看预览。
    """
    total = sum(width for _, width in geo.bits)
    narrowest = min(width for _, width in geo.bits) * (geo.x1 - geo.x0) / total
    if narrowest < geo.stroke * _MIN_UNIT_RATIO:
        raise ValueError(
            f"{geo.px}px: narrowest run {narrowest:.2f}px < "
            f"stroke {geo.stroke:.2f}px * {_MIN_UNIT_RATIO} — pulses will fuse"
        )


def _trace_points(geo: Geometry) -> list[tuple[float, float]]:
    """把（电平, 位宽）序列展开成折线顶点。"""
    total = sum(width for _, width in geo.bits)
    unit = (geo.x1 - geo.x0) / total
    points: list[tuple[float, float]] = []
    cursor = geo.x0
    for bit, width in geo.bits:
        y = geo.low_y if bit == "D" else geo.high_y
        left, right = cursor, cursor + width * unit
        cursor = right
        if not points:
            points.append((left, y))
        elif points[-1][1] != y:
            points.append((left, y))  # 垂直跳变沿
        points.append((right, y))
    return points


def _dominant_spans(geo: Geometry) -> list[tuple[float, float]]:
    """所有显性位的 (左, 右) 像素区间。"""
    total = sum(width for _, width in geo.bits)
    unit = (geo.x1 - geo.x0) / total
    spans: list[tuple[float, float]] = []
    cursor = geo.x0
    for bit, width in geo.bits:
        if bit == "D":
            spans.append((cursor, cursor + width * unit))
        cursor += width * unit
    return spans


def _rounded_polyline(points: list[tuple[float, float]], radius: float) -> str:
    """折线 -> 圆角路径（每个拐角用二次曲线倒角）。"""
    if len(points) < 2:
        return ""
    parts = [f"M {points[0][0]:.2f} {points[0][1]:.2f}"]
    for index in range(1, len(points) - 1):
        previous, current, following = points[index - 1], points[index], points[index + 1]
        in_dx, in_dy = current[0] - previous[0], current[1] - previous[1]
        out_dx, out_dy = following[0] - current[0], following[1] - current[1]
        in_len = (in_dx ** 2 + in_dy ** 2) ** 0.5
        out_len = (out_dx ** 2 + out_dy ** 2) ** 0.5
        if in_len == 0 or out_len == 0:
            parts.append(f"L {current[0]:.2f} {current[1]:.2f}")
            continue
        cut = min(radius, in_len / 2, out_len / 2)
        enter = (current[0] - in_dx / in_len * cut, current[1] - in_dy / in_len * cut)
        leave = (current[0] + out_dx / out_len * cut, current[1] + out_dy / out_len * cut)
        parts.append(f"L {enter[0]:.2f} {enter[1]:.2f}")
        parts.append(f"Q {current[0]:.2f} {current[1]:.2f} {leave[0]:.2f} {leave[1]:.2f}")
    last = points[-1]
    parts.append(f"L {last[0]:.2f} {last[1]:.2f}")
    return " ".join(parts)


def build_svg(geo: Geometry) -> str:
    """生成指定边长的 SVG（viewBox = 设备像素坐标，1 单位 = 1 设备像素）。"""
    px = geo.px
    points = _trace_points(geo)
    trace_path = _rounded_polyline(points, geo.cut)
    rim_width = max(px * 0.014, 1.0)
    rim = rim_width / 2

    # trace 渐变必须用 userSpaceOnUse：纯水平路径的 objectBoundingBox 高度为 0，
    # 按 bbox 归一化的渐变会整段不渲染（小尺寸总线只剩一个橙点就是这个 bug）。
    defs = f"""    <linearGradient id="bg" x1="0" y1="0" x2="0" y2="1">
      <stop offset="0%" stop-color="{NAVY_TOP}"/>
      <stop offset="100%" stop-color="{NAVY_BOTTOM}"/>
    </linearGradient>
    <linearGradient id="trace" gradientUnits="userSpaceOnUse"
                    x1="{geo.x0:.2f}" y1="0" x2="{geo.x1:.2f}" y2="0">
      <stop offset="0%" stop-color="{CYAN_DARK}"/>
      <stop offset="100%" stop-color="{CYAN_LIGHT}"/>
    </linearGradient>
    <radialGradient id="node" cx="35%" cy="30%" r="75%">
      <stop offset="0%" stop-color="{ORANGE_LIGHT}"/>
      <stop offset="100%" stop-color="{ORANGE_DARK}"/>
    </radialGradient>"""

    glow = ""
    if geo.glow > 0:
        defs += f"""
    <radialGradient id="glow" cx="50%" cy="50%" r="50%">
      <stop offset="0%" stop-color="{CYAN_DARK}" stop-opacity="{geo.glow}"/>
      <stop offset="100%" stop-color="{CYAN_DARK}" stop-opacity="0"/>
    </radialGradient>"""
        glow = (
            f'  <ellipse cx="{px / 2:.2f}" cy="{px / 2:.2f}" '
            f'rx="{px * 0.44:.2f}" ry="{px * 0.26:.2f}" fill="url(#glow)"/>\n'
        )

    highlight = ""
    if geo.highlight:
        defs += """
    <linearGradient id="sheen" x1="0" y1="0" x2="0" y2="1">
      <stop offset="0%" stop-color="#FFFFFF" stop-opacity="0.10"/>
      <stop offset="55%" stop-color="#FFFFFF" stop-opacity="0"/>
    </linearGradient>"""
        highlight = (
            f'  <rect x="0" y="0" width="{px}" height="{px}" '
            f'rx="{geo.tile_rx:.2f}" ry="{geo.tile_rx:.2f}" fill="url(#sheen)"/>\n'
        )

    extras = ""
    if geo.terminals:
        # 终端点用同一条 userSpaceOnUse 渐变填充。固定成 CYAN_LIGHT 的话，右端点和
        # 已是该色的线身同色，节点会被线身吞掉——只剩左端看得出一个节点。
        radius = geo.stroke * 0.80
        extras += (
            f'  <circle cx="{points[0][0]:.2f}" cy="{points[0][1]:.2f}" r="{radius:.2f}" fill="url(#trace)"/>\n'
            f'  <circle cx="{points[-1][0]:.2f}" cy="{points[-1][1]:.2f}" r="{radius:.2f}" fill="url(#trace)"/>\n'
        )

    # ACK 节点压在最后一个显性位底端：接收节点在 ACK 槽拉显性位应答
    left, right = _dominant_spans(geo)[-1]
    ack_x, ack_y = (left + right) / 2, geo.low_y
    radius = min(max(geo.stroke * 0.95, px * 0.045), (right - left) * 0.5)
    extras += (
        f'  <circle cx="{ack_x:.2f}" cy="{ack_y:.2f}" r="{radius * 1.38:.2f}" fill="{NAVY_BOTTOM}"/>\n'
        f'  <circle cx="{ack_x:.2f}" cy="{ack_y:.2f}" r="{radius:.2f}" fill="url(#node)"/>\n'
    )

    return f"""<?xml version="1.0" encoding="UTF-8"?>
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {px} {px}" width="{px}" height="{px}" role="img" aria-labelledby="title desc">
  <title id="title">PeakCan Host logo</title>
  <desc id="desc">CAN bus line with a dominant pulse train and an orange ACK node, on a navy tile.</desc>
  <defs>
{defs}
  </defs>

  <rect x="0" y="0" width="{px}" height="{px}" rx="{geo.tile_rx:.2f}" ry="{geo.tile_rx:.2f}" fill="url(#bg)"/>
  <rect x="{rim:.2f}" y="{rim:.2f}" width="{px - 2 * rim:.2f}" height="{px - 2 * rim:.2f}" rx="{max(geo.tile_rx - rim, 0):.2f}" ry="{max(geo.tile_rx - rim, 0):.2f}"
        fill="none" stroke="{RIM_COLOR}" stroke-opacity="{RIM_OPACITY}" stroke-width="{rim_width:.2f}"/>
{highlight}{glow}  <path d="{trace_path}" fill="none" stroke="url(#trace)" stroke-width="{geo.stroke:.2f}"
        stroke-linecap="round" stroke-linejoin="round"/>
{extras}</svg>
"""


def render(svg: str, px: int, supersample: int = 4) -> Image.Image:
    """SVG -> RGBA 位图。超采样后 Lanczos 缩小，避免小尺寸出现锯齿台阶。"""
    scale = supersample if px <= 64 else 2
    raw = cairosvg.svg2png(bytestring=svg.encode("utf-8"), output_width=px * scale, output_height=px * scale)
    return Image.open(io.BytesIO(raw)).convert("RGBA").resize((px, px), Image.LANCZOS)


def render_size(px: int) -> Image.Image:
    return render(build_svg(geometry_for(px)), px)


def _dib_frame(image: Image.Image) -> bytes:
    """32bpp BITMAPINFOHEADER + BGRA（自下而上）+ AND 掩码。"""
    width, height = image.size
    header = struct.pack(
        "<IiiHHIIiiII",
        40, width, height * 2, 1, 32, 0, width * height * 4, 0, 0, 0, 0,
    )
    pixels = image.tobytes("raw", "BGRA")
    rows = [pixels[row * width * 4:(row + 1) * width * 4] for row in range(height)]
    xor = b"".join(reversed(rows))
    mask_stride = ((width + 31) // 32) * 4
    return header + xor + bytes(mask_stride * height)


def write_ico(frames: dict[int, Image.Image], path: Path) -> None:
    """写出多帧 ICO。<128px 用 DIB（老 shell / 安装包兼容性最好），>=128px 用 PNG。"""
    entries: list[bytes] = []
    payloads: list[bytes] = []
    offset = 6 + 16 * len(frames)
    for size, image in sorted(frames.items()):
        if size >= 128:
            buffer = io.BytesIO()
            image.save(buffer, format="PNG")
            payload = buffer.getvalue()
        else:
            payload = _dib_frame(image)
        entries.append(
            struct.pack(
                "<BBBBHHII",
                0 if size >= 256 else size,
                0 if size >= 256 else size,
                0, 0, 1, 32, len(payload), offset,
            )
        )
        payloads.append(payload)
        offset += len(payload)

    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("wb") as handle:
        handle.write(struct.pack("<HHH", 0, 1, len(frames)))
        for entry in entries:
            handle.write(entry)
        for payload in payloads:
            handle.write(payload)


# 字体：Segoe UI 没有 CJK 字形，含中文的行必须用微软雅黑（msyh.ttc 自带拉丁字形）。
# 按"文件名存在与否"回退是不够的——segoeui.ttf 确实存在，中文照样渲染成豆腐块。
_LATIN_FONT = "segoeuib.ttf"
_CJK_FONT = "msyh.ttc"


def _font(name: str, size: int) -> ImageFont.FreeTypeFont:
    path = Path("C:/Windows/Fonts") / name
    if not path.exists():
        raise FileNotFoundError(f"missing font: {path}")
    return ImageFont.truetype(str(path), size)


def _fit_font(name: str, text: str, start: int, budget: int) -> ImageFont.FreeTypeFont:
    """从 start 字号往下收，直到 text 的实际墨迹宽度不超过 budget。

    字宽和字号不是线性关系（hint + kerning），所以逐步降 1px 实测，而不是按比例换算。
    OG card 上副标题就因为直接用 icon_px*0.135 字号而被右边界裁掉。
    """
    probe = ImageDraw.Draw(Image.new("RGBA", (8, 8)))
    for size in range(start, 7, -1):
        font = _font(name, size)
        left, _, right, _ = probe.textbbox((0, 0), text, font=font)
        if right - left <= budget:
            return font
    return _font(name, 8)


def _wordmark_card(width: int, height: int, icon_px: int, out: Path) -> None:
    """banner / OG card 共用版式：左侧图标 + 右侧字标（替代旧版居中小图标 + 大片留白）。"""
    card = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    draw = ImageDraw.Draw(card)
    for y in range(height):
        ratio = y / max(height - 1, 1)
        draw.line(
            [(0, y), (width, y)],
            fill=(
                int(0x16 + (0x0A - 0x16) * ratio),
                int(0x20 + (0x0F - 0x20) * ratio),
                int(0x38 + (0x1E - 0x38) * ratio),
                255,
            ),
        )

    icon = render_size(icon_px)
    icon_x = int(width * 0.075)
    card.alpha_composite(icon, (icon_x, (height - icon_px) // 2))

    text_x = icon_x + icon_px + int(icon_px * 0.26)
    budget = width - text_x - int(width * 0.06)  # 右侧留白，标题/副标题都不得越过
    title = "PeakCan Host"
    subtitle = "CAN / CAN FD 总线监控 · 诊断 · 回放 · HIL"
    title_font = _fit_font(_LATIN_FONT, title, int(icon_px * 0.30), budget)
    sub_font = _fit_font(_CJK_FONT, subtitle, int(icon_px * 0.135), budget)
    title_ascent, title_descent = title_font.getmetrics()
    sub_ascent, sub_descent = sub_font.getmetrics()
    gap = int(icon_px * 0.13)
    block_h = title_ascent + title_descent + gap + sub_ascent + sub_descent
    top = (height - block_h) // 2
    draw.text((text_x, top), title, font=title_font, fill=(0xF5, 0xF7, 0xFB, 255))
    draw.text(
        (text_x, top + title_ascent + title_descent + gap),
        subtitle,
        font=sub_font,
        fill=(0x72, 0xE6, 0xEC, 255),
    )
    card.save(out)


def _mobile_icon_svgs() -> tuple[str, str, str]:
    """MAUI 三件套：appicon.svg（背景）/ appiconfg.svg（前景）/ splash.svg。

    之前这三个文件是 MAUI 模板原样的紫底 + ".NET" 字样，跟品牌完全无关。
    MauiIcon 的 Color 属性负责背景色，所以 appicon.svg 留纯色底、前景画标记。
    """
    geo = geometry_for(456)
    px = geo.px
    points = _trace_points(geo)
    trace_path = _rounded_polyline(points, geo.cut)
    left, right = _dominant_spans(geo)[-1]
    ack_x, ack_y = (left + right) / 2, geo.low_y
    radius = min(max(geo.stroke * 0.95, px * 0.045), (right - left) * 0.5)

    foreground = f"""<?xml version="1.0" encoding="UTF-8" standalone="no"?>
<svg xmlns="http://www.w3.org/2000/svg" width="{px}" height="{px}" viewBox="0 0 {px} {px}" version="1.1">
  <title>PeakCan Host</title>
  <defs>
    <linearGradient id="trace" gradientUnits="userSpaceOnUse" x1="{geo.x0:.2f}" y1="0" x2="{geo.x1:.2f}" y2="0">
      <stop offset="0%" stop-color="{CYAN_DARK}"/>
      <stop offset="100%" stop-color="{CYAN_LIGHT}"/>
    </linearGradient>
    <radialGradient id="node" cx="35%" cy="30%" r="75%">
      <stop offset="0%" stop-color="{ORANGE_LIGHT}"/>
      <stop offset="100%" stop-color="{ORANGE_DARK}"/>
    </radialGradient>
  </defs>
  <path d="{trace_path}" fill="none" stroke="url(#trace)" stroke-width="{geo.stroke:.2f}"
        stroke-linecap="round" stroke-linejoin="round"/>
  <circle cx="{points[0][0]:.2f}" cy="{points[0][1]:.2f}" r="{geo.stroke * 0.80:.2f}" fill="url(#trace)"/>
  <circle cx="{points[-1][0]:.2f}" cy="{points[-1][1]:.2f}" r="{geo.stroke * 0.80:.2f}" fill="url(#trace)"/>
  <circle cx="{ack_x:.2f}" cy="{ack_y:.2f}" r="{radius * 1.38:.2f}" fill="{NAVY_BOTTOM}"/>
  <circle cx="{ack_x:.2f}" cy="{ack_y:.2f}" r="{radius:.2f}" fill="url(#node)"/>
</svg>
"""

    # MauiIcon 的 Color 负责背景；appicon.svg 本身只需给出同色底板供预览
    background = f"""<?xml version="1.0" encoding="UTF-8" standalone="no"?>
<svg xmlns="http://www.w3.org/2000/svg" width="{px}" height="{px}" viewBox="0 0 {px} {px}" version="1.1">
  <rect x="0" y="0" width="{px}" height="{px}" fill="{MAUI_BACKGROUND}"/>
</svg>
"""

    # splash 画在 MauiSplashScreen 的 Color 背景上，所以前景必须是透明底
    splash = f"""<?xml version="1.0" encoding="UTF-8" standalone="no"?>
<svg xmlns="http://www.w3.org/2000/svg" width="{px}" height="{px}" viewBox="0 0 {px} {px}" version="1.1">
  <title>PeakCan Host</title>
  <defs>
    <linearGradient id="trace" gradientUnits="userSpaceOnUse" x1="{geo.x0:.2f}" y1="0" x2="{geo.x1:.2f}" y2="0">
      <stop offset="0%" stop-color="{CYAN_DARK}"/>
      <stop offset="100%" stop-color="{CYAN_LIGHT}"/>
    </linearGradient>
    <radialGradient id="node" cx="35%" cy="30%" r="75%">
      <stop offset="0%" stop-color="{ORANGE_LIGHT}"/>
      <stop offset="100%" stop-color="{ORANGE_DARK}"/>
    </radialGradient>
  </defs>
  <path d="{trace_path}" fill="none" stroke="url(#trace)" stroke-width="{geo.stroke:.2f}"
        stroke-linecap="round" stroke-linejoin="round"/>
  <circle cx="{points[0][0]:.2f}" cy="{points[0][1]:.2f}" r="{geo.stroke * 0.80:.2f}" fill="url(#trace)"/>
  <circle cx="{points[-1][0]:.2f}" cy="{points[-1][1]:.2f}" r="{geo.stroke * 0.80:.2f}" fill="url(#trace)"/>
  <circle cx="{ack_x:.2f}" cy="{ack_y:.2f}" r="{radius * 1.38:.2f}" fill="{MAUI_BACKGROUND}"/>
  <circle cx="{ack_x:.2f}" cy="{ack_y:.2f}" r="{radius:.2f}" fill="url(#node)"/>
</svg>
"""
    return background, foreground, splash


def generate(out_assets: Path, out_docs: Path) -> None:
    out_assets.mkdir(parents=True, exist_ok=True)
    out_docs.mkdir(parents=True, exist_ok=True)

    (out_assets / "peakcan-host-logo.svg").write_text(build_svg(geometry_for(1024)), encoding="utf-8")

    frames = {size: render_size(size) for size in ICO_SIZES}
    for size in PNG_SIZES:
        image = frames[size] if size in frames else render_size(size)
        image.save(out_assets / f"peakcan-host-logo-{size}.png")

    write_ico(frames, out_assets / "peakcan-host-logo.ico")
    render_size(240).save(out_assets / "peakcan-host-icon-240.png")

    _wordmark_card(1280, 320, 232, out_assets / "peakcan-host-banner.png")
    _wordmark_card(1280, 640, 360, out_assets / "peakcan-host-og-card.png")
    _wordmark_card(1280, 640, 360, out_docs / "og-card.png")

    # out_assets 的上一级是 src/PeakCan.Host.App，Mobile 与它同级，所以要再上两级。
    mobile = out_assets.parent.parent / "PeakCan.Host.Mobile" / "Resources"
    if mobile.parent.exists():
        background, foreground, splash = _mobile_icon_svgs()
        (mobile / "AppIcon" / "appicon.svg").write_text(background, encoding="utf-8")
        (mobile / "AppIcon" / "appiconfg.svg").write_text(foreground, encoding="utf-8")
        (mobile / "Splash" / "splash.svg").write_text(splash, encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, default=None, help="只输出到该目录（预览用），不覆盖仓库资源")
    args = parser.parse_args()

    if args.out is None:
        generate(ASSETS, DOCS)
        print(f"written: {ASSETS}")
        print(f"written: {DOCS / 'og-card.png'}")
        print(f"written: {ASSETS.parent.parent / 'PeakCan.Host.Mobile' / 'Resources'}")
    else:
        root = args.out if args.out.is_absolute() else REPO / args.out
        generate(root / "assets", root / "docs")
        print(f"preview written: {root}")


if __name__ == "__main__":
    main()
