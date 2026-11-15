"""Snapshot-based PDF overlay editing. Includes PDFium text-object replacement."""
import argparse
import hashlib
import io
import json
import math
import re
import sys
from pathlib import Path
from contextlib import closing, ExitStack
from xml.sax.saxutils import escape
sys.path.insert(0, str(Path(__file__).resolve().parent))

from pypdf import PdfReader, PdfWriter, Transformation, filters
from pypdf.errors import LimitReachedError
from pypdf.generic import NameObject, DictionaryObject, ArrayObject, DecodedStreamObject, NumberObject
from pypdf.annotations import Text
import pypdfium2 as pdfium


MAX_EDIT_SOURCE_BYTES = 200_000_000


LINE_DASH_PATTERNS = {'solid': [], 'dotted': [1, 2], 'dashed': [4, 3],
                      'dashdot': [8, 3, 1, 3], 'dashdotdot': [8, 3, 1, 3, 1, 3]}

def source_hash(path):
    with path.open('rb') as stream: return hashlib.file_digest(stream, 'sha256').hexdigest()


def open_source(path, stream):
    if path.stat().st_size > MAX_EDIT_SOURCE_BYTES: raise ValueError('편집은 200MB 이하 PDF를 지원합니다.')
    reader = PdfReader(stream)
    if reader.is_encrypted: raise ValueError('암호 PDF 편집은 아직 지원하지 않습니다.')
    if not 1 <= len(reader.pages) <= 500: raise ValueError('편집은 1~500쪽 PDF를 지원합니다.')
    root = reader.trailer['/Root']
    form = root.get('/AcroForm')
    if form:
        form = form.get_object()
        if form.get('/Fields') or form.get('/XFA'): raise ValueError('입력 양식·전자서명이 포함된 PDF 편집은 아직 지원하지 않습니다.')
    if root.get('/Perms') or root.get('/Collection'): raise ValueError('전자서명·PDF 포트폴리오 편집은 아직 지원하지 않습니다.')
    names = root.get('/Names')
    if names and names.get_object().get('/EmbeddedFiles'): raise ValueError('첨부 파일이 있는 PDF 편집은 아직 지원하지 않습니다.')
    return reader


def geometry(page, extra_rotation=0):
    box = page.cropbox; media = page.mediabox
    x = max(float(box.left), float(media.left)); y = max(float(box.bottom), float(media.bottom))
    w = min(float(box.right), float(media.right))-x; h = min(float(box.top), float(media.top))-y
    unit = float(page.get('/UserUnit', 1))
    angle = (page.rotation+extra_rotation) % 360
    if angle not in (0, 90, 180, 270) or min(w, h, unit) <= 0: raise ValueError('지원하지 않는 PDF 페이지 크기·회전입니다.')
    width, height = (h*unit, w*unit) if angle in (90, 270) else (w*unit, h*unit)
    matrices = {
        0: (1/unit, 0, 0, 1/unit, x, y),
        90: (0, 1/unit, -1/unit, 0, x+w, y),
        180: (-1/unit, 0, 0, -1/unit, x+w, y+h),
        270: (0, -1/unit, 1/unit, 0, x, y+h),
    }
    return width, height, matrices[angle]


def inspect(path):
    with path.open('rb') as stream:
        reader = open_source(path, stream)
        pages = []
        for index, page in enumerate(reader.pages):
            width, height, _ = geometry(page)
            notes = []
            annotations = page.annotations
            for reference in annotations if isinstance(annotations, ArrayObject) else ():
                try:
                    annotation = reference.get_object()
                    if annotation.get('/Subtype') not in ('/Text', '/FreeText', '/Highlight', '/Underline', '/StrikeOut', '/Squiggly'):
                        continue
                    contents = annotation.get('/Contents')
                    if isinstance(contents, str) and contents.strip():
                        notes.append(dict(text=contents.strip(), author=str(annotation.get('/T', ''))))
                except (AttributeError, KeyError, TypeError, ValueError):
                    continue
            pages.append(dict(sourceIndex=index, width=width, height=height, notes=notes))
        return dict(sourceSha256=source_hash(path), pages=pages)


def render(path, index, rotation, target, plan_path=None, max_size=1800, region=None):
    with path.open('rb') as stream:
        render_page(path, open_source(path, stream), index, rotation, target, plan_path, max_size, region)


def render_page(path, reader, index, rotation, target, plan_path, max_size, region=None):
    if not 0 <= index < len(reader.pages) or rotation not in (0, 90, 180, 270): raise ValueError('잘못된 페이지 또는 회전입니다.')
    if target.exists(): raise ValueError('새 미리보기 파일을 지정하세요.')
    cleaned = None
    if plan_path:
        plan = json.loads(plan_path.read_text(encoding='utf-8-sig'))
        if plan.get('sourceSha256') != source_hash(path): raise ValueError('원본 PDF가 변경됐습니다.')
        specification = next((p for p in plan['pages'] if p['sourceIndex'] == index), None)
        if specification:
            from pdf_text_edit import cleaned_page
            cleaned = cleaned_page(reader, index, specification.get('elements', []), geometry, rotation)
    with pdfium.PdfDocument(cleaned if cleaned else str(path)) as document:
        page = document[0 if cleaned else index]
        scale = min(8, max(160, min(4200, max_size)) / max(page.get_size()))
        if region:
            from pdf_viewport import render_bitmap
            bitmap = render_bitmap(page, rotation, region)
        else:
            bitmap = page.render(scale=scale, rotation=rotation)
        if cleaned and not region:
            from pdf_text_edit import groups
            layouts=[{k:v for k,v in g.items() if not k.startswith('_')} for g in groups(page,reader.pages[index],geometry)]
            target.with_suffix('.carets.json').write_text(json.dumps(layouts,ensure_ascii=False),encoding='utf-8')
        try: bitmap.to_pil().save(target, format='PNG')
        finally: bitmap.close(); page.close()


def scalar(value):
    number = float(value)
    if not math.isfinite(number): raise ValueError('잘못된 편집 좌표입니다.')
    return number


def draw_note_region(canvas, element, height, source_index, local=True):
    region = element.get('noteRegion')
    if element['kind'] != 'note' or not region or region['sourceIndex'] != source_index:
        return
    x, y, w, h = (scalar(region[key]) for key in ('x', 'y', 'width', 'height'))
    if min(w, h) <= 0:
        return
    nx = scalar(element['x']) + scalar(element['width'])/2
    ny = scalar(element['y']) + scalar(element['height'])/2
    canvas.saveState()
    canvas.setStrokeColorRGB(1, 140/255, 0)
    canvas.setLineWidth(1.5)
    canvas.setDash(6, 4.5)
    canvas.rect(x, height-y-h, w, h)
    if local:
        half_w = scalar(element['width'])/2
        half_h = scalar(element['height'])/2
        angle = math.radians(int(element.get('rotation', 0)))
        c, s = math.cos(angle), math.sin(angle)
        starts = ((x, y), (x+w, y), (x, y+h), (x+w, y+h))
        ends = [(nx+dx*c-dy*s, ny+dx*s+dy*c)
                for dy in (-half_h, half_h) for dx in (-half_w, half_w)]
        start, end = min(((a, b) for a in starts for b in ends), key=lambda pair: math.dist(*pair))
        canvas.line(start[0], height-start[1], end[0], height-end[1])
    canvas.restoreState()


def draw_element(canvas, element, width, height, font):
    from reportlab.lib import colors
    from reportlab.lib.styles import ParagraphStyle
    from reportlab.platypus import Paragraph
    from reportlab.lib.utils import ImageReader
    from PIL import Image
    x, y, w, h = [scalar(element[key]) for key in ('x', 'y', 'width', 'height')]
    angle = int(element.get('rotation', 0))
    if not 0 <= angle < 360 or min(w, h) <= 0: raise ValueError('잘못된 편집 항목 크기입니다.')
    radians = math.radians(angle)
    cosine, sine = abs(math.cos(radians)), abs(math.sin(radians))
    cw, ch = w*cosine+h*sine, w*sine+h*cosine
    cx, cy = x+w/2, y+h/2
    if cx-cw/2 < -.5 or cy-ch/2 < -.5 or cx+cw/2 > width+.5 or cy+ch/2 > height+.5: raise ValueError('편집 항목을 페이지 안으로 옮겨 주세요.')
    kind = element['kind']
    if kind=='replace' and element.get('preserveSourceStyle'):return
    canvas.saveState()
    try:
        canvas.translate(cx, height-cy); canvas.rotate(-angle); canvas.translate(-w/2, -h/2)
        if kind in ('line', 'arrow', 'rectangle', 'ellipse', 'highlight', 'underline', 'strikeout', 'freehand'):
            color = element.get('color', '#111111')
            fill = element.get('fill', 'none')
            if fill != 'none' and element.get('fillUsesStrokeColor'): fill = color
            if not re.fullmatch(r'#[0-9a-fA-F]{6}', color) or (fill != 'none' and not re.fullmatch(r'#[0-9a-fA-F]{6}', fill)): raise ValueError('잘못된 도형 색상')
            stroke = scalar(element.get('strokeWidth', 2))
            if not .1 <= stroke <= 20: raise ValueError('잘못된 선 두께')
            canvas.setStrokeColor(colors.HexColor(color)); canvas.setLineWidth(stroke)
            canvas.setFillColor(colors.HexColor(fill if fill != 'none' else color))
            line_style = element.get('lineStyle') or ('dashed' if element.get('dashed') else 'solid')
            patterns = LINE_DASH_PATTERNS
            if not isinstance(line_style, str) or line_style not in patterns: raise ValueError('잘못된 선종류')
            canvas.setDash([stroke*v for v in patterns[line_style]])
            # Continuous line vertices are already stored as exact endpoints.
            inset = 0 if kind == 'line' else min(stroke/2, w/2, h/2)
            if kind == 'line' and line_style == 'solid':
                canvas.setLineCap(1)
            if kind == 'highlight':
                canvas.setFillColor(colors.HexColor(color)); canvas.setFillAlpha(.3); canvas.rect(inset, inset, max(.1,w-2*inset), max(.1,h-2*inset), fill=1, stroke=0)
            elif kind in ('rectangle','ellipse'):
                opacity = scalar(element.get('fillOpacity', 1))
                if not 0 <= opacity <= 1: raise ValueError('잘못된 채움 불투명도')
                if fill != 'none' and opacity < 1: canvas.setFillAlpha(opacity)
                if kind == 'rectangle': canvas.rect(inset,inset,max(.1,w-2*inset),max(.1,h-2*inset),fill=int(fill!='none'),stroke=1)
                else: canvas.ellipse(inset,inset,w-inset,h-inset,fill=int(fill!='none'),stroke=1)
            else:
                points = element.get('points', [[0,0],[1,1]])
                if not 1 <= len(points) <= 10000 or any(len(p)!=2 or any(not 0<=scalar(v)<=1 for v in p) for p in points): raise ValueError('잘못된 곡선 좌표')
                points = [(inset+p[0]*(w-2*inset), h-inset-p[1]*(h-2*inset)) for p in points]
                path = canvas.beginPath();path.moveTo(*points[0])
                for point in points[1:]: path.lineTo(*point)
                canvas.drawPath(path)
                if kind == 'arrow' and len(points)>1:
                    a,b=points[-2:]; angle=math.atan2(b[1]-a[1],b[0]-a[0]); length=min(math.dist(a,b)/2,min(w,h)/2,max(6,stroke*4))
                    canvas.setDash()
                    for offset in (-.5,.5): canvas.line(*b,b[0]-length*math.cos(angle+offset),b[1]-length*math.sin(angle+offset))
        elif kind == 'stamp':
            path = Path(element['imagePath'])
            if path.suffix.lower() not in ('.png', '.jpg', '.jpeg') or path.stat().st_size > 20_000_000: raise ValueError('도장은 20MB 이하 PNG/JPG를 사용하세요.')
            with Image.open(path) as image:
                if image.width*image.height > 40_000_000: raise ValueError('도장 이미지 크기 한도 초과')
                opacity = scalar(element.get('imageOpacity', 1))
                if not 0 <= opacity <= 1:
                    raise ValueError('도장 투명도는 0~100%여야 합니다.')
                if opacity == 0:
                    return
                rgba = image.convert('RGBA')
                if opacity < 1:
                    rgba.putalpha(rgba.getchannel('A').point([round(value * opacity) for value in range(256)]))
                canvas.drawImage(ImageReader(rgba), 0, 0, width=w, height=h, mask='auto')
        elif kind in ('text', 'note', 'replace'):
            text = element.get('text', '')
            if kind == 'replace' and not text.strip(): return
            if not text.strip() or len(text) > 5000: raise ValueError('내용은 1~5000자로 입력하세요.')
            size = scalar(element.get('fontSize', 14))
            if not 6 <= size <= 96: raise ValueError('글자 크기는 6~96으로 지정하세요.')
            color = element.get('color', '#111111')
            if not re.fullmatch(r'#[0-9a-fA-F]{6}', color): raise ValueError('잘못된 글자 색상입니다.')
            pad = 3 if kind == 'note' else 1
            if kind == 'note':
                canvas.setFillColor(colors.HexColor('#FFF3AF')); canvas.setStrokeColor(colors.HexColor('#D6BB55'))
                canvas.roundRect(0, 0, w, h, 4, fill=1, stroke=1)
            elif kind == 'text':
                fill = element.get('textBoxFill', 'none')
                border = element.get('textBoxBorderColor', 'none')
                if any(value != 'none' and (not isinstance(value, str) or not re.fullmatch(r'#[0-9a-fA-F]{6}', value)) for value in (fill, border)):
                    raise ValueError('잘못된 글상자 색상입니다.')
                if fill != 'none':
                    opacity = scalar(element.get('fillOpacity', 1))
                    if not 0 <= opacity <= 1: raise ValueError('잘못된 글상자 채움 불투명도입니다.')
                    canvas.saveState()
                    canvas.setFillColor(colors.HexColor(fill))
                    canvas.setFillAlpha(opacity)
                    canvas.rect(0, 0, w, h, fill=1, stroke=0)
                    canvas.restoreState()
                if border != 'none':
                    stroke = scalar(element.get('textBoxBorderWidth', 1))
                    if not .5 <= stroke <= 8: raise ValueError('잘못된 글상자 테두리 두께입니다.')
                    stroke = min(stroke, w, h)
                    border_style = element.get('textBoxBorderLineStyle', 'solid')
                    if not isinstance(border_style, str) or border_style not in LINE_DASH_PATTERNS:
                        raise ValueError('잘못된 글상자 테두리 선 종류입니다.')
                    canvas.saveState()
                    canvas.setDash([stroke * part for part in LINE_DASH_PATTERNS[border_style]])
                    canvas.setStrokeColor(colors.HexColor(border))
                    canvas.setLineWidth(stroke)
                    canvas.rect(stroke/2, stroke/2, w-stroke, h-stroke, fill=0, stroke=1)
                    canvas.restoreState()
            selected_font = {'Malgun Gothic': font, 'Gulim': 'TOPDF-Gulim', 'Batang': 'TOPDF-Batang'}.get(element.get('fontFamily', 'Malgun Gothic'), font)
            style = ParagraphStyle('TOPDF', alignment={'left':0,'center':1,'right':2}.get(element.get('alignment','left'),0), fontName=selected_font, fontSize=size, leading=size*1.35, textColor=colors.HexColor(color), wordWrap='CJK')
            paragraph = Paragraph(escape(text).replace('\n', '<br/>'), style)
            _, needed = paragraph.wrap(w-pad*2, max(1, h-pad*2))
            if needed > h-pad*2+.5: raise ValueError('글자가 영역을 벗어납니다. 항목을 키우거나 글자 크기·내용을 줄여 주세요.')
            text_bottom = (h-needed)/2 if kind == 'text' else h-pad-needed
            paragraph.drawOn(canvas, pad, text_bottom)
        else: raise ValueError('지원하지 않는 편집 항목입니다.')
    finally: canvas.restoreState()


def export(path, plan_path, target):
    declared_stream_limit = filters.MAX_DECLARED_STREAM_LENGTH
    try:
        # Export copies encoded image streams. Keep all decompression limits intact.
        filters.MAX_DECLARED_STREAM_LENGTH = max(declared_stream_limit, MAX_EDIT_SOURCE_BYTES)
        with path.open('rb') as stream:
            export_pages(path, open_source(path, stream), plan_path, target)
    except LimitReachedError as exc:
        raise ValueError('PDF 내부 데이터가 처리 한도를 초과했습니다. 편집 파일(.topdf)로 작업을 저장할 수 있습니다.') from exc
    finally:
        filters.MAX_DECLARED_STREAM_LENGTH = declared_stream_limit


def export_pages(path, reader, plan_path, target):
    from reportlab.pdfgen.canvas import Canvas
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.ttfonts import TTFont
    import os
    if target.exists() or target.resolve() == path.resolve(): raise ValueError('기존 파일을 덮어쓸 수 없습니다.')
    if plan_path.stat().st_size > 10_000_000: raise ValueError('편집 계획 크기 한도 초과')
    plan = json.loads(plan_path.read_text(encoding='utf-8-sig'))
    if plan.get('sourceSha256') != source_hash(path): raise ValueError('편집용 PDF가 변경됐습니다. 다시 열어 주세요.')
    pages = plan.get('pages', [])
    indices = [int(p['sourceIndex']) for p in pages]
    if not indices or len(indices) != len(set(indices)) or any(i < 0 or i >= len(reader.pages) for i in indices): raise ValueError('잘못된 페이지 순서입니다.')
    if sum(len(p.get('elements', [])) for p in pages) > 5000: raise ValueError('편집 항목은 5000개까지 지원합니다.')
    has_text = any(e['kind'] in ('text', 'note', 'replace') for p in pages for e in p.get('elements', []))
    font = 'Helvetica'
    if has_text:
        font_path = Path(os.environ.get('WINDIR', 'C:/Windows'))/'Fonts'/'malgun.ttf'
        if not font_path.is_file(): raise ValueError('한글 글자 저장에 Windows 맑은 고딕 글꼴이 필요합니다.')
        pdfmetrics.registerFont(TTFont('TOPDF-Malgun', str(font_path))); font = 'TOPDF-Malgun'
        for name, filename in [('Gulim','gulim.ttc'),('Batang','batang.ttc')]:
            if any(e.get('fontFamily')==name for p in pages for e in p.get('elements', [])):
                pdfmetrics.registerFont(TTFont('TOPDF-'+name, str(font_path.parent/filename) if (font_path.parent/filename).is_file() else str(font_path), subfontIndex=0))
    writer = PdfWriter(); writer.append(reader, pages=indices, import_outline=True)
    regions = {}
    for specification in pages:
        for element in specification.get('elements', []):
            if element['kind'] == 'note' and element.get('noteRegion'):
                origin = element['noteRegion']['sourceIndex']
                regions.setdefault(origin, []).append((element, origin == specification['sourceIndex']))
    overlays = []  # Keep reader identities/streams alive until pypdf finishes cloning resources.
    for position, specification in enumerate(pages):
        rotation = int(specification.get('rotation', 0))
        if rotation not in (0, 90, 180, 270): raise ValueError('잘못된 페이지 회전입니다.')
        page = writer.pages[position]
        from pdf_text_edit import cleaned_page
        cleaned = cleaned_page(reader, specification['sourceIndex'], specification.get('elements', []), geometry, rotation)
        if cleaned:
            replacement_reader = PdfReader(cleaned); overlays.append(replacement_reader)
            replacement_page = replacement_reader.pages[0]
            for key in ('/Contents', '/Resources'):
                if key in replacement_page:
                    cloned=replacement_page[key].clone(writer)
                    if key=='/Contents' and hasattr(cloned,'get_data'):cloned=writer._add_object(cloned)
                    page[NameObject(key)] = cloned
            # PDFium may put page transparency settings in the cleaned page.
            if '/Group' in replacement_page: page[NameObject('/Group')] = replacement_page['/Group'].clone(writer)
        width, height, matrix = geometry(page, rotation)
        if rotation: page.rotate(rotation)
        elements = [e for e in specification.get('elements', []) if not(e['kind']=='replace' and e.get('preserveSourceStyle'))]
        page_regions = regions.get(specification['sourceIndex'], [])
        if elements or page_regions:
            # Real PDFs can share content/resources between distinct pages. Isolate
            # the container before merging so overlays cannot leak into other pages.
            content = page.get_contents()
            if content is not None:
                isolated = DecodedStreamObject(); isolated.set_data(content.get_data())
                page[NameObject('/Contents')] = writer._add_object(isolated.flate_encode())
            resources = DictionaryObject()
            original_resources = page.get('/Resources', {})
            if hasattr(original_resources, 'get_object'): original_resources = original_resources.get_object()
            for key, value in original_resources.items():
                resolved = value.get_object() if hasattr(value, 'get_object') else value
                if isinstance(resolved, DictionaryObject): resources[key] = DictionaryObject(dict(resolved))
                elif isinstance(resolved, ArrayObject): resources[key] = ArrayObject(resolved)
                else: resources[key] = value
            page[NameObject('/Resources')] = resources
            stream = io.BytesIO(); canvas = Canvas(stream, pagesize=(width, height), pageCompression=1)
            for element, local in page_regions:
                draw_note_region(canvas, element, height, specification['sourceIndex'], local)
            for element in elements:
                draw_element(canvas, element, width, height, font)
                if element['kind'] == 'note':
                    x, y = Transformation(matrix).apply_on((scalar(element['x']), height-scalar(element['y'])))
                    annotation = Text(rect=(x, y, x, y), text=element['text'])
                    # The page already contains the note's appearance. Keep the comment without a second icon.
                    annotation[NameObject('/F')] = NumberObject(32)
                    writer.add_annotation(position, annotation)
            canvas.save(); stream.seek(0)
            overlays.append(PdfReader(stream))
            overlay = overlays[-1].pages[0]
            page.merge_transformed_page(overlay, Transformation(matrix), expand=False)
    if reader.metadata: writer.add_metadata({str(k): str(v) for k, v in reader.metadata.items() if v is not None})
    writer.add_metadata({'/Producer': 'TOPDF PDF Editor'})
    with target.open('xb') as output: writer.write(output)
    with target.open('rb') as stream:
        if len(PdfReader(stream).pages) != len(pages): raise ValueError('저장된 PDF 페이지 수가 다릅니다.')


def append_pages(source, extra, target):
    if extra is None:
        raise ValueError('삽입할 PDF가 필요합니다.')
    with source.open('rb') as original_stream, extra.open('rb') as added_stream:
        original = open_source(source, original_stream)
        added = open_source(extra, added_stream)
        if len(original.pages) + len(added.pages) > 500:
            raise ValueError('삽입 후 원본 페이지 수는 500쪽 이하여야 합니다.')
        writer = PdfWriter(clone_from=original)
        writer.append(added, import_outline=False)
        with target.open('xb') as output:
            writer.write(output)
    with target.open('rb') as output:
        open_source(target, output)


def combine_pdfs(sources, target):
    if len(sources) < 2:
        raise ValueError('결합할 PDF를 두 개 이상 선택하세요.')
    writer = PdfWriter()
    with ExitStack() as stack:
        for source in sources:
            stream = stack.enter_context(source.open('rb'))
            writer.append(open_source(source, stream), import_outline=True)
            if len(writer.pages) > 500:
                raise ValueError('결합 결과는 500쪽 이하여야 합니다.')
        with target.open('xb') as output:
            writer.write(output)


def region_text(source, index, rotation, bounds):
    x, y, w, h = bounds
    with source.open('rb') as stream:
        reader = open_source(source, stream)
        width, height, (a,b,c,d,e,f) = geometry(reader.pages[index], rotation)
        corners = [(a*px+c*py+e, b*px+d*py+f)
                   for px in (x, x+w) for py in (height-y-h, height-y)]
        xs, ys = zip(*corners)
        with pdfium.PdfDocument(str(source)) as document:
            with closing(document[index]) as page:
                with closing(page.get_textpage()) as text:
                    return text.get_text_bounded(min(xs), min(ys), max(xs), max(ys)).strip()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('operation', choices=['inspect', 'render', 'text', 'region-text', 'export', 'append', 'combine'])
    parser.add_argument('source', type=Path); parser.add_argument('output', type=Path)
    parser.add_argument('--page', type=int, default=0); parser.add_argument('--rotation', type=int, default=0)
    parser.add_argument('--plan', type=Path)
    parser.add_argument('--append', type=Path)
    parser.add_argument('--input', type=Path, action='append', default=[])
    parser.add_argument('--include-invisible', action='store_true')
    parser.add_argument('--bounds', nargs=4, type=float)
    parser.add_argument('--region', nargs=5, type=float)
    parser.add_argument('--max-size',type=int,default=1800)
    args = parser.parse_args()
    if args.operation == 'inspect': args.output.write_text(json.dumps(inspect(args.source), ensure_ascii=False), encoding='utf-8')
    elif args.operation == 'region-text':
        args.output.write_text(region_text(args.source, args.page, args.rotation, args.bounds), encoding='utf-8')
    elif args.operation == 'text':
        from pdf_text_edit import text_layer
        with args.source.open('rb') as stream:
            reader = open_source(args.source, stream)
            text = text_layer(reader, args.page, geometry, args.include_invisible)
        args.output.write_text(json.dumps(text, ensure_ascii=False), encoding='utf-8')
    elif args.operation == 'render': render(args.source, args.page, args.rotation, args.output, args.plan, args.max_size, args.region)
    elif args.operation == 'append': append_pages(args.source, args.append, args.output)
    elif args.operation == 'combine': combine_pdfs([args.source, *args.input], args.output)
    else: export(args.source, args.plan, args.output)


if __name__ == '__main__':
    try: main()
    except Exception as error: print(str(error), file=sys.stderr); sys.exit(1)
