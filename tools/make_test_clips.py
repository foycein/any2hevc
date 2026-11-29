"""Builds a small test library for any2hevc: every rule the app follows has a clip that exercises it.

Usage: python make_test_clips.py OUTDIR FFMPEG_BIN_DIR   (needs Pillow: pip install pillow)
Never point the app at your real library for testing: use the folder this makes.
"""
import os, struct, subprocess, sys
from PIL import Image, ImageDraw, ImageFont

OUT, FFDIR = sys.argv[1], sys.argv[2]
FF = os.path.join(FFDIR, "ffmpeg.exe" if os.name == "nt" else "ffmpeg")
LIB = os.path.join(OUT, "any2hevc test library")
SECS = "62"  # the app skips clips of a minute or less
FONT = next(f for f in [
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
    os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts", "arialbd.ttf"),
    os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts", "segoeuib.ttf"),
] if os.path.exists(f))


def run(*args):
    # A clip made by an earlier run is kept (on a busy PC they take hours); each is written under a temporary name
    # first, so one cut off part way is made again.
    out = args[-1]
    if os.path.exists(out):
        print("already made:", out, flush=True)
        return
    stem, ext = os.path.splitext(out)
    print("ffmpeg", " ".join(a if " " not in a else repr(a) for a in args)[:300], flush=True)
    subprocess.run([FF, "-hide_banner", "-loglevel", "error", "-y", *args[:-1], stem + ".part" + ext], check=True)
    os.replace(stem + ".part" + ext, out)


def path(rel):
    p = os.path.join(LIB, rel)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    return p


def ts(t):
    h, rem = divmod(t, 3600)
    m, s = divmod(rem, 60)
    return f"{int(h):02}:{int(m):02}:{int(s):02},{int(round((s - int(s)) * 1000)):03}"


def srt(file, lines, encoding="utf-8"):
    with open(file, "w", encoding=encoding) as f:
        for i, (a, b, text) in enumerate(lines, 1):
            f.write(f"{i}\n{ts(a)} --> {ts(b)}\n{text}\n\n")
    return file


def ass_time(t):
    h, rem = divmod(t, 3600)
    m, s = divmod(rem, 60)
    return f"{int(h)}:{int(m):02}:{s:05.2f}"


DIALOGUE = [
    (1.0, 4.0, "The night train leaves at midnight."),
    (5.0, 8.0, "If we miss it, we lose the map forever."),
    (9.0, 12.0, "Then we run. Grab the lantern."),
    (13.0, 16.0, "Wait... someone is following us."),
    (17.0, 20.0, "Keep your voice down."),
    (21.0, 24.0, "The conductor knows who we are."),
    (25.0, 28.0, "He promised he would never tell."),
    (30.0, 33.0, "Promises break, just like old bridges."),
    (35.0, 38.0, "We're almost at the border."),
    (40.0, 43.0, "Show them the tickets, not the map."),
    (45.0, 48.0, "Welcome to the other side."),
    (50.0, 54.0, "Now the real journey begins."),
]

# ---------------------------------------------------------------- PGS (Blu-ray picture subtitles) with real text

def pgs_segment(pts, kind, body):
    t = int(pts * 90000)
    return b"PG" + struct.pack(">II", t, 0) + bytes([kind]) + struct.pack(">H", len(body)) + body


def rle(pixels, w, h):
    out = bytearray()
    for y in range(h):
        x = 0
        row = pixels[y * w:(y + 1) * w]
        while x < w:
            c = row[x]
            n = 1
            while x + n < w and row[x + n] == c and n < 16383:
                n += 1
            if c == 0:
                out += bytes([0, n]) if n < 64 else bytes([0, 0x40 | (n >> 8), n & 0xFF])
            elif n < 3:
                out += bytes([c]) * n
            elif n < 64:
                out += bytes([0, 0x80 | n, c])
            else:
                out += bytes([0, 0xC0 | (n >> 8), n & 0xFF, c])
            x += n
        out += b"\x00\x00"
    return bytes(out)


def text_bitmap(text, size=56):
    font = ImageFont.truetype(FONT, size)
    tmp = ImageDraw.Draw(Image.new("L", (10, 10)))
    box = tmp.multiline_textbbox((0, 0), text, font=font, stroke_width=4, align="center")
    w, h = box[2] - box[0] + 16, box[3] - box[1] + 16
    fill = Image.new("L", (w, h), 0)
    stroke = Image.new("L", (w, h), 0)
    ImageDraw.Draw(stroke).multiline_text((8 - box[0], 8 - box[1]), text, font=font, fill=255, stroke_width=4, stroke_fill=255, align="center")
    ImageDraw.Draw(fill).multiline_text((8 - box[0], 8 - box[1]), text, font=font, fill=255, align="center")
    f, s = fill.load(), stroke.load()
    px = []
    for y in range(h):
        for x in range(w):
            px.append(1 if f[x, y] > 128 else 2 if s[x, y] > 128 else 0)  # 1 white, 2 black outline, 0 clear
    return px, w, h


def write_sup(file, subs, screen_w, screen_h, top=()):
    out = bytearray()
    num = 0
    for i, (a, b, text) in enumerate(subs):
        px, w, h = text_bitmap(text)
        x = (screen_w - w) // 2
        y = 60 if i in top else screen_h - h - 70
        body = rle(px, w, h)
        pcs = struct.pack(">HHB", screen_w, screen_h, 0x10) + struct.pack(">H", num) + bytes([0x80, 0, 0, 1]) + \
            struct.pack(">HBBHH", 0, 0, 0, x, y)
        num += 1
        out += pgs_segment(a, 0x16, pcs)
        out += pgs_segment(a, 0x17, bytes([1, 0]) + struct.pack(">HHHH", x, y, w, h))
        # palette: 0 transparent, 1 white, 2 black (Y, Cr, Cb, A)
        out += pgs_segment(a, 0x14, bytes([0, 0, 0, 16, 128, 128, 0, 1, 235, 128, 128, 255, 2, 16, 128, 128, 255]))
        length = len(body) + 4
        ods = bytes([0, 0, 0, 0xC0]) + length.to_bytes(3, "big") + struct.pack(">HH", w, h) + body
        if len(ods) > 65000:
            raise SystemExit("subtitle bitmap too big for one segment")
        out += pgs_segment(a, 0x15, ods)
        out += pgs_segment(a, 0x80, b"")
        clear = struct.pack(">HHB", screen_w, screen_h, 0x10) + struct.pack(">H", num) + bytes([0, 0, 0, 0])
        num += 1
        out += pgs_segment(b, 0x16, clear)
        out += pgs_segment(b, 0x17, bytes([1, 0]) + struct.pack(">HHHH", x, y, w, h))
        out += pgs_segment(b, 0x80, b"")
    with open(file, "wb") as f:
        f.write(out)
    return file


# ---------------------------------------------------------------- clips

work = os.path.join(OUT, "work")
os.makedirs(work, exist_ok=True)
tone = lambda freq, ch: ["-f", "lavfi", "-t", SECS, "-i", f"sine=frequency={freq}:sample_rate=48000" + (f",aformat=channel_layouts={ch}" if ch else "")]

# 1. A movie with everything to tidy: lossless 5.1 original, a French dub, a commentary, English subs with junk lines,
#    French subs, download junk next to it, and a sample clip.
eng_srt = srt(os.path.join(work, "night-eng.srt"),
              [(0.2, 0.9, "Subtitles by FastSubs - www.example-subs.com")] +
              [(a, b, ("[TRAIN WHISTLE BLOWS]\n" if i == 0 else "MARA: " if i == 3 else "") + t) for i, (a, b, t) in enumerate(DIALOGUE)] +
              [(58.0, 60.0, "Support us on Patreon")])
fre_srt = srt(os.path.join(work, "night-fre.srt"), [(a, b, "FR: " + t) for a, b, t in DIALOGUE])
movie = path("Movies/Night Train (2020)/Night Train (2020).mkv")
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=1920x1080:r=24000/1001",
    *tone(220, "5.1"), *tone(330, "stereo"), *tone(440, "stereo"), "-i", eng_srt, "-i", fre_srt,
    "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:a", "-map", "4", "-map", "5",
    "-c:v", "libx264", "-preset", "veryfast", "-b:v", "9M", "-pix_fmt", "yuv420p",
    "-c:a:0", "flac", "-c:a:1", "aac", "-c:a:2", "aac", "-c:s", "srt",
    "-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=English", "-disposition:a:0", "default",
    "-metadata:s:a:1", "language=fre", "-metadata:s:a:1", "title=French",
    "-metadata:s:a:2", "language=eng", "-metadata:s:a:2", "title=Director's Commentary",
    "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=fre", movie)
d = os.path.dirname(movie)
open(os.path.join(d, "RARBG.txt"), "w").write("Torrent downloaded from RARBG")
open(os.path.join(d, "www.YTS.MX.jpg"), "wb").write(b"\xff\xd8\xff\xe0not really a jpeg")
Image.new("RGB", (200, 300), (40, 60, 90)).save(os.path.join(d, "poster.jpg"))
# Cut from the release the way real samples are (same encoding, a few seconds): a tiny fraction of the film's size.
run("-f", "lavfi", "-t", "3", "-i", "testsrc2=s=1920x1080:r=24000/1001", "-c:v", "libx264", "-preset", "veryfast", "-b:v", "9M",
    "-pix_fmt", "yuv420p", path("Movies/Night Train (2020)/Sample/night.train.2020.1080p-sample.mkv"))

# 2. Real 4K HDR10 (HEVC 10-bit with mastering metadata), E-AC-3 audio, Blu-ray picture subtitles with text.
sup = write_sup(os.path.join(work, "bright.sup"), DIALOGUE, 3840, 2160, top={2})
hdr = path("Movies/Bright Lights (2021)/Bright Lights (2021).mkv")
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=3840x2160:r=24", *tone(260, "5.1"), "-i", sup,
    "-map", "0:v", "-map", "1:a", "-map", "2",
    "-vf", "format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc",
    "-c:v", "libx265", "-preset", "ultrafast", "-crf", "20",
    "-x265-params", "hdr10=1:repeat-headers=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:"
                    "master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400",
    "-c:a", "eac3", "-b:a", "640k", "-c:s", "copy",
    "-metadata:s:a:0", "language=eng", "-metadata:s:s:0", "language=eng", hdr)

# 3. "4K" that is really upscaled 1080p.
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=1920x1080:r=24,scale=3840:2160:flags=bicubic", *tone(300, "stereo"),
    "-c:v", "libx264", "-preset", "ultrafast", "-crf", "16", "-c:a", "aac", "-metadata:s:a:0", "language=eng",
    path("Movies/Upscaled (2018)/Upscaled (2018).mkv"))

# 4. Anime: Japanese original first, an English dub, styled English subs with a sign at the top, the font attached.
ass = os.path.join(work, "anime.ass")
with open(ass, "w", encoding="utf-8") as f:
    f.write("[Script Info]\nScriptType: v4.00+\nPlayResX: 1920\nPlayResY: 1080\n\n[V4+ Styles]\n"
            "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n"
            "Style: Default,Arial,64,&H00FFFFFF,&H000000FF,&H00000000,&H80000000,-1,0,0,0,100,100,0,0,1,3,1,2,40,40,50,1\n"
            "Style: Sign,Arial,48,&H0000FFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,0,8,40,40,40,1\n\n"
            "[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n")
    anime_lines = [
        "Sensei, the Sky Academy entrance exam starts tomorrow!",
        "Don't call me sensei, Haru-kun. Just Kaito.",
        "Your chakra-wings aren't ready yet.",
        "I'll prove it! Believe it, dattebayo!",
        "The Guardian of the Seventh Gate is watching.",
        "Then let him watch. I'm not afraid.",
    ]
    for i, t in enumerate(anime_lines):
        a = 2 + i * 8
        f.write(f"Dialogue: 0,{ass_time(a)},{ass_time(a + 4)},Default,Haru,0,0,0,,{t}\n")
    f.write(f"Dialogue: 1,{ass_time(3)},{ass_time(9)},Sign,,0,0,0,,{{\\pos(960,120)}}SKY ACADEMY - ENTRANCE\n")
    f.write(f"Dialogue: 1,{ass_time(26)},{ass_time(31)},Sign,,0,0,0,,Seventh Gate\n")
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=1920x1080:r=24000/1001", *tone(500, "stereo"), *tone(600, "stereo"), "-i", ass,
    "-attach", FONT, "-metadata:s:t:0", "mimetype=application/x-truetype-font", "-metadata:s:t:0", "filename=" + os.path.basename(FONT),
    "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3",
    "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-c:a", "aac", "-c:s", "ass",
    "-metadata:s:a:0", "language=jpn", "-disposition:a:0", "default", "-metadata:s:a:1", "language=eng", "-metadata:s:a:1", "title=English Dub",
    "-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=Full Subtitles",
    path("TV/Sky Academy/Season 01/Sky Academy - S01E01.mkv"))

# 5. Anime episode with Japanese subtitles only: has to be translated (Japanese -> English -> Arabic).
jpn = srt(os.path.join(work, "anime-jpn.srt"), [
    (2, 6, "先生、空のアカデミーの入学試験は明日です！"),
    (10, 14, "先生と呼ぶな、ハル君。カイトでいい。"),
    (18, 22, "お前のチャクラの翼はまだ準備できていない。"),
    (26, 30, "証明してみせる！まっすぐ自分の言葉は曲げねぇ、だってばよ！"),
    (34, 38, "第七の門の守護者が見ている。"),
    (42, 46, "見させておけ。俺は怖くない。"),
])
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=1920x1080:r=24000/1001", *tone(510, "stereo"), "-i", jpn,
    "-map", "0:v", "-map", "1:a", "-map", "2", "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-c:a", "aac", "-c:s", "srt",
    "-metadata:s:a:0", "language=jpn", "-metadata:s:s:0", "language=jpn",
    path("TV/Sky Academy/Season 01/Sky Academy - S01E02.mkv"))

# 6. A plain episode with no subtitles at all, as MP4; and the next episode twice (a duplicate), once as an SD AVI.
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=1280x720:r=25", *tone(700, "stereo"),
    "-c:v", "libx264", "-preset", "veryfast", "-c:a", "aac", "-metadata:s:a:0", "language=eng",
    path("TV/Plain Show/Season 01/Plain Show - S01E01.mp4"))
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=640x480:r=25", *tone(710, "stereo"),
    "-c:v", "mpeg4", "-q:v", "5", "-c:a", "libmp3lame", "-b:a", "128k",
    path("TV/Plain Show/Season 01/Plain Show - S01E02.avi"))
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=1280x720:r=25", *tone(710, "stereo"),
    "-c:v", "libx264", "-preset", "veryfast", "-c:a", "aac", "-metadata:s:a:0", "language=eng",
    path("TV/Plain Show/Season 01/Plain Show - S01E02 - 720p.mkv"))

# 7. Interlaced 1080i broadcast in a TS that doesn't start at 0, with AC-3.
run("-f", "lavfi", "-t", SECS, "-i", "testsrc2=s=1920x1080:r=25", *tone(800, "stereo"),
    "-vf", "tinterlace=mode=interleave_top,setfield=tff", "-c:v", "mpeg2video", "-b:v", "12M", "-flags", "+ilme+ildct", "-top", "1",
    "-c:a", "ac3", "-b:a", "384k", "-metadata:s:a:0", "language=eng", "-output_ts_offset", "1.4", "-f", "mpegts",
    path("Movies/Old Broadcast (1995)/Old Broadcast (1995).ts"))

# 8. A DVD copied as a folder: must be left exactly as it is.
run("-f", "lavfi", "-t", "10", "-i", "testsrc2=s=720x576:r=25", *tone(900, "stereo"),
    "-c:v", "mpeg2video", "-c:a", "mp2", "-f", "vob", path("Movies/Disc Rip (2005)/VIDEO_TS/VTS_01_1.VOB"))


# ---------------------------------------------------------------- real speech (Windows voices): the listen check needs
# words that are said, and at least 20 lines; every clip above has only tones.

def speak(name, lines, seed, hold=None):
    """Each line said by the Windows voices in turn, one after another with uneven gaps (an even rhythm would let a
    track that is a line off still look in sync), and hold[1] s of silence after line hold[0]. Returns the 48 kHz WAV,
    each line's (start, end) where the voice is heard, and the length."""
    import array, random, wave
    rate, tmp = 48000, os.path.join(work, name)
    os.makedirs(tmp, exist_ok=True)
    with open(os.path.join(tmp, "lines.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(lines))
    # One line of the file per line said (Windows PowerShell's ConvertFrom-Json hands a JSON array on as one item).
    ps = ("Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
          "$v = @($s.GetInstalledVoices() | Where-Object Enabled | ForEach-Object { $_.VoiceInfo.Name }); "
          "$f = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(48000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono); "
          "$l = @(Get-Content -Encoding UTF8 'TMP\\lines.txt'); "
          "for ($i = 0; $i -lt $l.Count; $i++) { $s.SelectVoice($v[$i % $v.Count]); $s.SetOutputToWaveFile('TMP\\' + $i + '.wav', $f); $s.Speak($l[$i]) }; "
          "$s.SetOutputToNull(); $s.Dispose()").replace("TMP", tmp)
    subprocess.run(["powershell", "-NoProfile", "-NonInteractive", "-Command", ps], check=True)
    rng, t, cues, track = random.Random(seed), 1.5, [], array.array("h")
    for i in range(len(lines)):
        with wave.open(os.path.join(tmp, f"{i}.wav")) as w:
            assert (w.getframerate(), w.getsampwidth(), w.getnchannels()) == (rate, 2, 1)
            pcm = array.array("h", w.readframes(w.getnframes()))
        a = next(k for k in range(len(pcm)) if abs(pcm[k]) > 600)
        b = next(k for k in range(len(pcm) - 1, -1, -1) if abs(pcm[k]) > 600)
        start = int(t * rate)
        track.frombytes(bytes(2 * (start - len(track))))
        track.extend(pcm[a:b + 1])
        cues.append((start / rate, len(track) / rate))
        t = len(track) / rate + rng.uniform(0.7, 2.6) + (hold[1] if hold and i == hold[0] else 0)
    total = max(62.0, len(track) / rate + 3)
    track.frombytes(bytes(2 * (int(total * rate) - len(track))))
    wav = os.path.join(work, name + ".wav")
    with wave.open(wav, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(track.tobytes())
    return wav, cues, total


STORY = [
    "Mara, the lighthouse lamp went out again last night.", "I know. The storm broke the glass on the north side.",
    "Then who kept the ships away from the rocks?", "Nobody did. That's why the fishing boat ran aground.",
    "Was anyone hurt?", "Two men from the village. They're with the doctor now.",
    "We have to fix the lamp before the next storm.", "The new glass won't arrive until Thursday.",
    "Thursday is too late. The radio says rain by tonight.", "Then we'll use the old lantern from the cellar.",
    "That lantern hasn't been lit in twenty years.", "It still has oil. I checked it this morning.",
    "You planned this, didn't you?", "I plan everything. That's my job.",
    "Bring the ladder. I'll carry the lantern.", "Careful on the stairs. The third step is loose.",
    "Who was the keeper before you?", "My father. And his mother before him.",
    "Did they ever let the light go out?", "Only once. The night my brother was born.",
    "Look, there's a ship out past the harbor.", "She's heading straight for the reef.",
    "Light it now! Quickly!", "It's burning. She's turning away.",
    "You saved them, Mara.", "The lighthouse saved them. I only struck the match.",
    "Will you teach me how to keep the light?", "Every night, until you can do it in your sleep.",
    "Then I'd better start tonight.", "Go and get some rest first. The storm is not over.",
    "I'll make tea for both of us.", "Make it strong. It's going to be a long night.",
]
STORY_AR = [  # written by a person, as Bazarr's downloads are
    "مارا، انطفأ مصباح المنارة مرة أخرى الليلة الماضية.", "أعلم. حطّمت العاصفة الزجاج في الجهة الشمالية.",
    "إذن من أبعد السفن عن الصخور؟", "لم يفعل أحد. لهذا جنح قارب الصيد.",
    "هل أصيب أحد؟", "رجلان من القرية. إنهما عند الطبيب الآن.",
    "يجب أن نصلح المصباح قبل العاصفة القادمة.", "لن يصل الزجاج الجديد قبل يوم الخميس.",
    "الخميس متأخر جدًا. يقول المذياع إن المطر سيهطل الليلة.", "إذن سنستخدم الفانوس القديم من القبو.",
    "لم يُشعل ذلك الفانوس منذ عشرين عامًا.", "ما زال فيه زيت. تفقدته هذا الصباح.",
    "لقد خططت لهذا، أليس كذلك؟", "أنا أخطط لكل شيء. هذا عملي.",
    "أحضر السلّم. سأحمل الفانوس.", "انتبه على الدرج. الدرجة الثالثة مخلخلة.",
    "من كان حارس المنارة قبلك؟", "أبي. وأمه من قبله.",
    "هل تركا الضوء ينطفئ يومًا؟", "مرة واحدة فقط. ليلة وُلد أخي.",
    "انظر، هناك سفينة خلف المرفأ.", "إنها متجهة مباشرة نحو الشعاب.",
    "أشعله الآن! بسرعة!", "إنه يشتعل. إنها تبتعد.",
    "لقد أنقذتهم يا مارا.", "المنارة أنقذتهم. أنا أشعلت عود الثقاب فقط.",
    "هل ستعلمني كيف أحرس الضوء؟", "كل ليلة، حتى تستطيع فعلها وأنت نائم.",
    "إذن من الأفضل أن أبدأ الليلة.", "اذهب واسترح أولًا. العاصفة لم تنتهِ بعد.",
    "سأعدّ الشاي لكلينا.", "اجعله قويًا. ستكون ليلة طويلة.",
]
CLASS = [
    "Good morning, everyone. Welcome to the first day of class.", "Please take a seat anywhere you like.",
    "My name is Daniel, and I'll be your teacher this year.", "We're going to start with a simple question.",
    "What would you do with one extra hour every day?", "I would sleep. Definitely sleep.",
    "That's an honest answer. Anyone else?", "I'd learn to play the piano.",
    "Why the piano?", "My grandmother played it every Sunday.",
    "Do you still have her piano?", "It's in our living room, but nobody touches it.",
    "Maybe this year someone will.", "I'd spend the hour outside, walking by the river.",
    "Walking is good for thinking.", "And you, at the back? You've been very quiet.",
    "I'd use it to finish my homework.", "Then you won't need it in my class.",
    "There's no homework this week.", "Really? Not even reading?",
    "Only one thing: notice how you spend your hours.", "Write it down every evening, just a few words.",
    "On Friday, we'll talk about what you found.", "Now, let's open our books to page one.",
]

if os.name == "nt":
    import random
    # 9. A film with speech, its English in sync, and two subtitle files next to it the way Bazarr leaves them: Arabic
    #    2.5 s late (Windows-1256), with an ad, a credit, two lines missing, three lines of another cut where nothing is
    #    said, one line left in English and one machine-like; and English that is another episode's.
    wav, cues, total = speak("spoken-word", STORY, seed=7, hold=(19, 12.0))
    eng = srt(os.path.join(work, "spoken-eng.srt"), [(a, b + 0.2, t) for (a, b), t in zip(cues, STORY)])
    film = path("Movies/Spoken Word (2022)/Spoken Word (2022).mkv")
    run("-f", "lavfi", "-t", f"{total:.3f}", "-i", "testsrc2=s=1920x1080:r=24000/1001", "-i", wav, "-i", eng,
        "-map", "0:v", "-map", "1:a", "-map", "2", "-c:v", "libx264", "-preset", "veryfast", "-b:v", "6M", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "160k", "-ac", "2", "-c:s", "srt",
        "-metadata:s:a:0", "language=eng", "-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=English", film)
    late, ar = 2.5, [(0.4, 2.9, "ترجمة فريق النجوم - www.subs-example.net")]
    for i, ((a, b), t) in enumerate(zip(cues, STORY_AR)):
        if i in (6, 26):
            continue
        ar.append((a + late, b + 0.2 + late, STORY[i] if i == 13 else "ضوء هو الآن! بسرعة!" if i == 22 else t))
        if i == 19:
            g = b + 1.5 + late
            ar += [(g, g + 2.5, "هذا لن يحدث مرة أخرى."), (g + 3.5, g + 6, "أعدك بذلك."), (g + 7, g + 9.5, "لنعد إلى البيت.")]
    ar.append((cues[-1][1] + 1 + late, cues[-1][1] + 3.5 + late, "تابعونا على www.subs-example.net"))
    srt(os.path.join(os.path.dirname(film), "Spoken Word (2022).ar.srt"), sorted(ar), encoding="cp1256")
    rng, t, wrong = random.Random(11), 3.0, []
    for line in CLASS:
        d = 1.2 + len(line) / 16
        wrong.append((t, t + d, line))
        t += d + rng.uniform(0.6, 3.2)
    srt(os.path.join(os.path.dirname(film), "Spoken Word (2022).en.srt"), wrong)

    # 10. A new episode that arrives while the app runs (copied in by the test, so it's outside the library here): speech
    #     and no subtitles at all, so its English can only come from what's said.
    wav, cues, total = speak("spoken-show", CLASS, seed=3)
    arrival = os.path.join(OUT, "arrivals", "TV", "Spoken Show", "Season 01", "Spoken Show - S01E01.mkv")
    os.makedirs(os.path.dirname(arrival), exist_ok=True)
    run("-f", "lavfi", "-t", f"{total:.3f}", "-i", "testsrc2=s=1280x720:r=25", "-i", wav,
        "-map", "0:v", "-map", "1:a", "-c:v", "libx264", "-preset", "veryfast", "-b:v", "3M", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "128k", "-ac", "2", "-metadata:s:a:0", "language=eng", arrival)
else:
    print("speech clips skipped: they need the Windows voices")

print("done:", LIB)
