const { once } = require('node:events');
const { setTimeout: delay } = require('node:timers/promises');

const reset = '\x1b[0m';
const paint = (code, text) => '\x1b[' + code + 'm' + text + reset;
const heading = title => paint('1;36', title);
const range = (length, fn) => Array.from({ length }, (_, i) => fn(i)).join('');
const lines = (...rows) => rows.join('\r\n') + '\r\n';

const welcome = lines(
  heading('SSH  /  DEVICE 01') + '    로컬 모의 장치',
  'demo  빠른 점검     help  전체 명령     exit  연결 종료'
);
const help = lines(
  heading('화면과 문자'),
  '  demo      주요 테스트 한 번에 보기',
  '  colors    ANSI 16색, 256색 표와 RGB 그라데이션',
  '  style     굵기, 밑줄, 반전과 기본색 복원',
  '  unicode   한글, 한자, 이모지와 글자 폭',
  '  split     한글과 색상 코드를 여러 번 나누어 전송',
  '  lines     줄바꿈, 탭, 지우기와 자동 줄바꿈',
  heading('키와 화면 갱신'),
  '  keys      누른 키와 수신 바이트 확인 (Ctrl+C 종료)',
  '  size      터미널 종류와 현재 열 · 행 수',
  '  progress  한 줄에서 진행률 갱신',
  '  screen    전체 화면에서 창 크기 변경 확인 (q 종료)',
  '  clear     현재 화면 지우기',
  heading('장치와 로그'),
  '  status    장치 상태        echo 문장    입력 확인',
  '  log       온도 5건         stream       실시간 로그',
  '  burst N   로그 N건 전송 (기본 1000, 최대 10000)',
  '  ↑ ↓ 기록   ← → 편집   Tab 완성   Ctrl+C 중지   exit 종료'
);

function ansi() {
  return [0, 1].map(bright => {
    const fg = 30 + bright * 60;
    return (bright ? '  90–97  ' : '  30–37  ') +
      range(8, i => paint(fg + i, ' Aa ')) + '  ' +
      range(8, i => paint(fg + 10 + i, '   '));
  }).join('\r\n');
}

function gradient(width) {
  const n = Math.min(60, Math.max(8, width - 5));
  return '  ' + range(n, i => {
    const t = i / (n - 1);
    const rgb = [0, 1, 2].map(k => Math.round(140 + 110 * Math.cos(2 * Math.PI * (t - k / 3))));
    return paint('48;2;' + rgb.join(';'), ' ');
  });
}

function colors(width) {
  const cols = width >= 70 ? 16 : 8;
  const cell = width >= 38 ? '    ' : '  ';
  let table = '';
  for (let i = 0; i < 256; i += cols) {
    table += lines('  ' + String(i).padStart(3) + ' ' +
      range(cols, j => paint('48;5;' + (i + j), cell)));
  }
  return lines(heading('ANSI 16') + '   글자색과 배경색', ansi(),
    heading('INDEX 256') + '   왼쪽 숫자는 각 줄의 첫 색상 번호입니다.') +
    table + lines(heading('RGB 24-bit') + '   띠가 부드럽게 이어지는지 보세요.',
      gradient(width), '  기본색으로 돌아온 문장입니다.');
}

const styles = '  ' + [[1, 'Bold'], [2, 'Dim'], [3, 'Italic'], [4, 'Underline'],
  [7, 'Reverse'], [9, 'Strike']].map(([code, label]) => paint(code, label)).join('   ') + '   Reset';
const unicode = lines(
  '  |ABCDEF|   |한글폭|   |東京駅|   |123456|',
  '  UTF-8    연결 정상  ·  25.3 °C  ·  café / cafe\u0301  ·  🚀 🔋'
);
const status = paint(32, 'OK') + ' | simulated device | 25.3 C | 연결 정상';

function reading(i) {
  const level = i % 11 === 0 ? paint('1;31', 'ERROR') : i % 5 === 0 ? paint(33, 'WARN ') : paint(32, 'INFO ');
  return lines('  ' + String(i).padStart(5, '0') + '  ' + level +
    '  TEMP=' + (25 + Math.sin(i / 6)).toFixed(1) + ' C  ' +
    (i % 11 === 0 ? '응답 시간 초과' : i % 5 === 0 ? '응답 지연' : '수신 정상'));
}

function lineSamples(width) {
  const cols = Math.max(10, width);
  return lines('CR+LF  첫 줄', 'CR+LF  다음 줄', 'TAB\tA\tB\tC',
    'CR     덮어쓰기 전\r\x1b[2KCR     이 문장만 남아야 합니다.',
    'BS     ABX\bC   왼쪽에 ABC가 보여야 합니다.',
    'LF     다음 줄에서 열 위치 확인\nLF',
    '자동 줄바꿈   열 수를 넘는 숫자 한 줄',
    range(cols + 12, i => (i + 1) % 10) + ' END');
}

// Each write is deliberately separate. TCP may still coalesce packets.
async function split(write, wait) {
  const bytes = Buffer.from(paint('1;32', '한글 정상') + '  |  ' + paint(36, 'UTF-8') + '  |  🚀\r\n');
  for (const byte of bytes) {
    write(Buffer.of(byte));
    await wait(12);
  }
}

async function play(channel, pty, command, arg, signal) {
  const write = data => channel.write(data);
  const wait = ms => delay(ms, undefined, { signal });
  const size = () => pty.term + '   ' + pty.cols + ' cols  ×  ' + pty.rows + ' rows';
  switch (command) {
    case 'status': return write(lines(status));
    case 'log': return write(range(5, i => lines('[sample ' + (i + 1) + '] TEMP=25.' + (i + 1) + ' C')));
    case 'echo': return write(lines(arg));
    case 'size': return write(lines(size()));
    case 'clear': return write('\x1b[2J\x1b[H');
    case 'colors': return write(colors(pty.cols));
    case 'style': return write(lines(styles, '  Reset부터 기본 서식으로 보여야 합니다.'));
    case 'unicode': return write(unicode + lines('  첫 줄의 묶음은 각각 6칸입니다.'));
    case 'lines': return write(lineSamples(pty.cols));
    case 'split':
      write(lines('한글과 색상이 깨지지 않는지 확인하세요.'));
      return split(write, wait);
    case 'demo':
      write(lines('', heading('01   ANSI 16') + '     글자색 / 배경색', ansi(),
        '', heading('02   RGB 24-bit') + '   부드러운 색 변화', gradient(pty.cols),
        '', heading('03   STYLE') + '       마지막 단어는 기본 서식', styles,
        '', heading('04   UTF-8') + '       각 묶음의 너비는 6칸') + unicode +
        lines('', heading('05   LOG') + '         정상 / 경고 / 오류') +
        reading(1) + reading(5) + reading(11) + lines('', heading('06   CR') + '          한 줄에서 100%까지 갱신'));
      // Fall through to the progress indicator.
    case 'progress':
      for (let i = 0; i <= 20; i++) {
        write('\r\x1b[2K  ' + paint(32, '█'.repeat(i)) + '░'.repeat(20 - i) + '  ' + i * 5 + '%');
        if (i < 20) await wait(command === 'demo' ? 45 : 120);
      }
      write('\r\n');
      if (command === 'demo') write(lines('  colors  256색 표    keys  키 입력    help  전체 명령'));
      return;
    case 'screen':
      write('\x1b[?1049h\x1b[?25l');
      try {
        for (let i = 0; i < 300; i++) {
          const frame = lines(heading('DEVICE 01   /   LIVE'), size(), '', status,
            gradient(pty.cols), '', '창 크기를 바꿔 보세요.   q  종료') + reading(i + 1);
          if (!write('\x1b[H\x1b[2J' + frame)) await once(channel, 'drain', { signal });
          await wait(200);
        }
      } finally {
        if (!channel.destroyed && !channel.writableEnded) write(reset + '\x1b[?25h\x1b[?1049l');
      }
      return;
    case 'stream':
    case 'burst': {
      const live = command === 'stream';
      const count = live ? 600 : Number(arg || '1000');
      if (!live && ((arg && !/^\d+$/.test(arg)) || count < 1 || count > 10000))
        return write(lines('burst 1~10000 사이의 정수를 입력하세요.'));
      write(lines('  ' + count + '건 전송   Ctrl+C 중지'));
      const batch = live ? 1 : 50;
      for (let start = 1; start <= count; start += batch) {
        const data = range(Math.min(batch, count - start + 1), i => reading(start + i));
        if (!write(data)) await once(channel, 'drain', { signal });
        await wait(live ? 100 : 1);
      }
      return write(lines('  전송 완료  ' + count + '건'));
    }
    case 'help': return write(help);
    default: return write(lines('명령을 확인하세요. help로 목록을 볼 수 있습니다.'));
  }
}

module.exports = { welcome, play };
