#!/usr/bin/env python3
"""Runs a command in a terminal and writes what it prints as an animated SVG, which a README shows as a picture:
    cast.py <out.svg> <what to show as typed> <command> [argument]...
Real output at the speed it came, except that no pause is longer than MAX_PAUSE. Exits with the command's status."""
import fcntl, html, os, pty, re, struct, sys, termios, time

COLUMNS, ROWS, MAX_PAUSE, HOLD = 112, 26, 1.2, 6.0
CELL, LINE, PAD, TOP = 7.83, 18, 16, 40
COLOURS = {"31": "#ff7b72", "32": "#56d364", "33": "#e3b341", "2": "#8b949e"}


def record(command):
    """[(seconds, text)] of the command's output, and its exit status."""
    pid, fd = pty.fork()
    if pid == 0:
        os.environ["TERM"] = "xterm-256color"
        os.execvp(command[0], command)
    fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", ROWS, COLUMNS, 0, 0))
    start, out = time.monotonic(), []
    while True:
        try:
            data = os.read(fd, 65536)
        except OSError:
            break
        if not data:
            break
        out.append((time.monotonic() - start, data))
        os.write(1, data)
    return out, os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1])


def lines(chunks):
    """[(seconds, [(column, text, class)])]: one entry per row of the terminal, long lines wrapped."""
    rows, rest, clock, last = [], b"", 0.0, 0.0
    for at, data in chunks:
        clock, last = clock + min(at - last, MAX_PAUSE), at
        *done, rest = (rest + data).split(b"\n")
        for raw in done:
            style, cells = "", []
            for part in re.split(r"(\x1b\[[0-9;]*m)", raw.decode("utf-8", "replace").rstrip("\r")):
                if part.startswith("\x1b["):
                    codes = [c for c in part[2:-1].split(";") if c and c != "0"]
                    style = " ".join(("b" if c == "1" else "c" + c) for c in codes)
                else:
                    cells += [(c, style) for c in part]
            for i in range(0, max(len(cells), 1), COLUMNS):
                spans = []
                for column, (char, style) in enumerate(cells[i:i + COLUMNS]):
                    if spans and spans[-1][2] == style:
                        spans[-1][1] += char
                    else:
                        spans.append([column, char, style])
                rows.append((clock, spans))
    return rows


def svg(typed, rows):
    typing = 0.07 * len(typed) + 0.6
    rows = [(typing + at, spans) for at, spans in rows]
    total = rows[-1][0] + HOLD
    width, height = round(COLUMNS * CELL + 2 * PAD) + 6, TOP + ROWS * LINE + PAD
    percent = lambda t: f"{100 * t / total:.2f}%"
    css, body = [], []
    # Row 0 is the prompt. A row is there from its moment on; without animations everything is, scrolled to the end.
    appear = {}
    for at, _ in rows:
        appear.setdefault(percent(at), f"r{len(appear)}")
    css += [f"@keyframes {name}{{0%{{opacity:0}}{at}{{opacity:1}}}}.{name}{{animation:{name} {total:.1f}s step-end infinite}}" for at, name in appear.items()]
    scroll = [(at, i + 2 - ROWS) for i, (at, _) in enumerate(rows) if i + 2 > ROWS]
    end = scroll[-1][1] if scroll else 0
    steps = {percent(at): f"{percent(at)}{{transform:translateY({-by * LINE}px)}}" for at, by in scroll}
    css.append(f"@keyframes s{{0%{{transform:none}}{''.join(steps.values())}}}.s{{transform:translateY({-end * LINE}px);animation:s {total:.1f}s step-end infinite}}")
    keys = "".join(f'<tspan class="k{i}">{html.escape(c)}</tspan>' for i, c in enumerate(typed))
    css += [f"@keyframes k{i}{{0%{{opacity:0}}{percent(0.4 + 0.07 * i)}{{opacity:1}}}}.k{i}{{animation:k{i} {total:.1f}s step-end infinite}}" for i in range(len(typed))]
    body.append(f'<text x="0" y="{LINE - 5}"><tspan class="c32">$ </tspan>{keys}</text>')
    for i, (at, spans) in enumerate(rows, 1):
        text = "".join(f'<tspan x="{column * CELL:.1f}"{f" class={chr(34)}{style}{chr(34)}" if style else ""}>{html.escape(chars)}</tspan>'
                       for column, chars, style in spans if chars.strip())
        if text:
            body.append(f'<text class="{appear[percent(at)]}" y="{(i + 1) * LINE - 5}">{text}</text>')
    colours = "".join(f".c{code}{{fill:{colour}}}" for code, colour in COLOURS.items())
    dots = "".join(f'<circle cx="{PAD + 6 + 18 * i}" cy="18" r="5.5" fill="{c}"/>' for i, c in enumerate(("#ff5f57", "#febc2e", "#28c840")))
    return f'''<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}" role="img" aria-label="{html.escape(typed, True)} in a terminal">
<style>text{{font:13px ui-monospace,SFMono-Regular,Menlo,Consolas,"DejaVu Sans Mono",monospace;fill:#e6edf3;white-space:pre}}.b{{font-weight:700}}{colours}
{"".join(css)}
@media (prefers-reduced-motion:reduce){{*{{animation:none!important}}}}</style>
<rect width="100%" height="100%" rx="10" fill="#0d1117"/>{dots}
<svg x="{PAD}" y="{TOP}" width="{width - 2 * PAD}" height="{ROWS * LINE}"><g class="s">
{chr(10).join(body)}
</g></svg>
</svg>
'''


if __name__ == "__main__":
    if len(sys.argv) < 4:
        sys.exit(__doc__)
    chunks, status = record(sys.argv[3:])
    if status == 0:
        with open(sys.argv[1], "w", encoding="utf-8") as f:
            f.write(svg(sys.argv[2], lines(chunks)))
    sys.exit(status)
