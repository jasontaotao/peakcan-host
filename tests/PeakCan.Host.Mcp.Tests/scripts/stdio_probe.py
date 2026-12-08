"""MCP stdio 冒烟：逐条发送并校验响应。用法：python -I stdio_probe.py <exe> <line1> ..."""
import json, subprocess, sys

exe, *requests = sys.argv[1:]
proc = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE, text=True, encoding="utf-8", bufsize=1)
for raw in requests:
    msg = json.loads(raw)
    proc.stdin.write(json.dumps(msg, ensure_ascii=False) + "\n")
    proc.stdin.flush()
    if "id" not in msg:
        continue
    while True:
        line = proc.stdout.readline()
        if not line:
            raise SystemExit("server closed stdout")
        reply = json.loads(line)
        if reply.get("id") == msg["id"]:
            print(json.dumps(reply, ensure_ascii=False))
            break
proc.stdin.close()
proc.wait(timeout=30)
