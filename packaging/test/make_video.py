"""Writes a minute of moving bars as raw video, so a build machine needs no encoder to try the player."""
import sys

W, H, FPS, SECONDS = 320, 180, 12, 70
COLOURS = [(235, 128, 128), (210, 16, 146), (145, 54, 34), (81, 90, 240), (41, 240, 110), (170, 166, 16)]


def main(path):
    chroma = [bytes(COLOURS[x * len(COLOURS) * 2 // W % len(COLOURS)][c] for x in range(W // 2)) * (H // 2) for c in (1, 2)]
    luma = bytes(COLOURS[x * len(COLOURS) // W][0] for x in range(W))
    with open(path, "wb") as f:
        f.write(f"YUV4MPEG2 W{W} H{H} F{FPS}:1 Ip A1:1 C420jpeg\n".encode())
        for n in range(FPS * SECONDS):
            x = n * 4 % (W - 24)  # a dark block walks across: two pictures of it tell playing from stuck
            block = luma[:x] + bytes([16]) * 24 + luma[x + 24:]
            f.write(b"FRAME\n" + luma * 60 + block * 60 + luma * (H - 120) + chroma[0] + chroma[1])


if __name__ == "__main__":
    main(sys.argv[1])
