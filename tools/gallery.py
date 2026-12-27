"""Index the app's own desktop test captures into a single local inspection file."""
import base64
import html
from pathlib import Path
import sys

screens = Path(sys.argv[1] if len(sys.argv) > 1 else 'artifacts/screens')
output = Path(sys.argv[2] if len(sys.argv) > 2 else 'artifacts/界面检查.html')
sections = {
    '一体指板': [('board-comparison', '同一拍的三种效果对照'), ('stage', '放大演奏视图'),
                 ('restrike', '连续扫弦与原位再拨'), ('strum-change', '换和弦与保留指位'),
                 ('perspective', '深色透视与品位标记'), ('mirror-capo', '左手镜像、高把位与变调夹')],
    '练习室': [('practice', '双谱与指板'), ('dark', '深色练习室'), ('live', '自动翻页与播放'),
             ('playing', '区间循环'), ('drill', '每节练 3 遍'), ('preroll', '预备拍'), ('focus', '专注模式'), ('staff', '五线谱'),
             ('tab', '六线谱'), ('hints', '建议指序与预告'), ('left', '左手模式'), ('dense', '宽音域与连续十六分音符'),
             ('dense-end', '跨四个八度的和音')],
    '下落与跟随': [('split', '双栏视图'), ('waterfall', '下落音轨'), ('waterfall-dark', '深色下落音轨'),
                   ('neck','单独显示指板'), ('dense-roll', '同弦连续高把位'), ('tracking', '听奏自动翻页'),
                   ('tracking-pause', '停弹时保留位置')],
    '曲谱与记录': [('library', '曲谱库'), ('history', '有练习数据'), ('emptyhistory', '空记录'), ('transcribed', '真实音频导入')],
    '窗口尺寸': [('wide', '宽屏'), ('short', '低高度'), ('small', '紧凑模式'), ('practice-150', '150% 渲染'),
                ('compact-200', '200% 渲染'), ('compact-edit-200', '200% 小节编辑器')],
    '导入与编谱': [('import', '导入方式'), ('audio', '候选谱'), ('compound', '6/8 与声道选择'),
                  ('channels', '识谱声道'), ('score', '选择音轨'), ('new', '新建曲谱'), ('edit', '编辑曲谱'),
                  ('more', '曲谱操作'), ('details', '曲谱信息'), ('export', '导出'), ('remove', '移出曲谱库'),
                  ('discard', '放弃编辑')],
    '教学工具': [('board', '指板与翻页'), ('speed', '变速与节拍器'), ('loop', '小节循环'), ('jump', '跳转'),
                ('lesson', '练习笔记'), ('tuner', '调音器'), ('follow', '演奏跟随'),
                ('input', '选择输入设备'), ('noinput','无输入设备'), ('mic-error','麦克风权限提示'),
                ('single', '逐音练习'), ('review', '本次跟随回顾'), ('smooth', '无停顿回顾')],
    '设置与提示': [('settings', '设置'), ('folder', '复制到新目录'), ('existing', '打开已有曲谱库'),
                  ('navigation', '小窗口导航'), ('text', '文本右键菜单'), ('help', '使用帮助'), ('keys', '快捷键'),
                  ('progress', '识谱进度'), ('error', '操作失败'), ('validation', '输入校验'),
                  ('recover', '曲谱库不可用'), ('exit', '退出保存失败')],
    '关于与许可': [('about', '关于'), ('license', '组件与素材来源')],
}
for path in sorted(screens.glob('m-license-*.png')):
    sections['关于与许可'].append((path.stem[2:], path.stem[10:]))
used = set()


def picture(key, title):
    file = screens / (key + '.png')
    encoded = base64.b64encode(file.read_bytes()).decode('ascii')
    used.add(file)
    label = html.escape(title)
    return f'<figure><button><img loading="lazy" alt="{label}" src="data:image/png;base64,{encoded}"></button><figcaption>{label}</figcaption></figure>'


def pair(key, title):
    if (screens / ('m-' + key + '.png')).exists():
        return picture('m-' + key, title+' · 浅色') + picture('d-' + key, title+' · 深色')
    return picture(key, title)


content = ''.join(f'<section id="s{i}"><h2>{group}</h2><div class="grid">'+
                  ''.join(pair(key, name) for key, name in pairs)+'</div></section>'
                  for i, (group, pairs) in enumerate(sections.items()))
nav = ''.join(f'<a href="#s{i}">{name}</a>' for i, name in enumerate(sections))
head = """<!doctype html><html lang="zh-CN"><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; script-src 'unsafe-inline'; style-src 'unsafe-inline'">
<title>弦页 · 界面检查</title><style>
*{box-sizing:border-box}body{margin:0;background:#f6f6f7;color:#242527;font:15px/1.65 'Segoe UI','Microsoft YaHei UI',sans-serif}
main{max-width:1440px;margin:auto;padding:40px 4%}header{margin-bottom:22px}h1{font-size:32px;letter-spacing:-.8px;margin:0}
h1 b{color:#c44923;font-size:15px;letter-spacing:0}p,figcaption{color:#63676f}p{margin:5px 0}
nav{display:flex;gap:7px;flex-wrap:wrap;position:sticky;top:0;background:#f6f6f7f5;z-index:3;padding:10px 0;border-bottom:1px solid #dedfe2}
a{padding:5px 12px;color:inherit;text-decoration:none;border-radius:8px}a:hover{background:#ffe7d9}
section{scroll-margin-top:70px}h2{margin:36px 0 12px;font-size:19px}.grid{display:grid;grid-template-columns:1fr 1fr;gap:16px}
figure{margin:0;background:white;padding:14px;border-radius:12px;border:1px solid #ebebed;display:grid;grid-template-rows:1fr auto;min-width:0}
button{cursor:zoom-in;margin:0;border:0;padding:0;background:none;height:100%;width:100%}img{display:block;max-width:100%;max-height:65vh;margin:auto;object-fit:contain}
figcaption{text-align:center;margin-top:12px;font-size:13px}dialog{max-width:98vw;max-height:98vh;border:none;background:transparent;padding:0}
dialog::backdrop{background:#101116da}dialog img{max-height:93vh;max-width:96vw;border-radius:8px;cursor:zoom-out}
@media(max-width:800px){main{padding:24px 12px}.grid{grid-template-columns:1fr}nav{position:static}}
</style><main><header><h1>弦页　<b>Fret Studio · Windows 11</b></h1>"""
tail = """</main><dialog aria-label="大图"><img alt="放大查看"></dialog><script>
const dialog=document.querySelector('dialog');document.querySelectorAll('figure button').forEach(button=>button.onclick=()=>{
const image=button.firstElementChild;dialog.firstElementChild.src=image.src;dialog.firstElementChild.alt=image.alt;dialog.showModal()});
dialog.onclick=()=>dialog.close();
</script></html>"""
intro = (f'<p>共 {len(used)} 张应用内截图。单击查看大图，点击大图或按 Esc 返回。</p>'
         '<p>本机 Windows 桌面实测。跟随演示使用合成吉他声，输入设备列表和回顾数据使用测试样例。深色弹窗采用紧凑尺寸，目录名称已替换。系统文件选择框单独验证，不截取文件列表。</p></header>')
output.parent.mkdir(exist_ok=True, parents=True)
output.write_text(head + intro + '<nav>' + nav + '</nav>' + content + tail, encoding='utf8')
unmatched = set(screens.glob('*.png')) - used
if unmatched:
    raise SystemExit('Missing screenshots from gallery: ' + str(unmatched))
print(output, len(used), 'screenshots')
