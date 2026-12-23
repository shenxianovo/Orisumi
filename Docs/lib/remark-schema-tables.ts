import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { embedSource } from 'fumadocs-core/mdx-plugins/stringifier';
import type { Nodes, Root } from 'mdast';
import type { VFile } from 'vfile';

interface Field {
  name: string;
  sqlType: string;
  description: string;
  unit: string;
  channel: string;
  together: string;
  emptyMeaning: string;
  notNull: boolean;
}

interface Kind {
  name: string;
  shape: string;
  keyMeaning: string;
  description: string;
  limitations: string;
  fields: Field[];
}

interface Schemas {
  columns: Record<string, string>;
  shared: Record<string, string>;
  sharedFields: Record<string, string>;
  sources: Record<string, Kind[]>;
}

const shapes: Record<string, string> = { state: '状态表', event: '事件表', attr: '属性表' };

/**
 * Replaces `<SchemaTables of="…" />` with Markdown generated from `lib/schemas.json`, so the table of contents,
 * search and Markdown export treat it like authored content. `of` is a source, `columns` or `shared`.
 */
export function remarkSchemaTables(this: { parse(text: string): Root }) {
  return async (tree: Root, file: VFile) => {
    for (const [index, node] of tree.children.entries()) {
      if (node.type !== 'mdxJsxFlowElement' || node.name !== 'SchemaTables') continue;
      const attribute = node.attributes.find((a) => a.type === 'mdxJsxAttribute' && a.name === 'of');
      const markdown = render(await load(file), String(attribute?.value));
      const content = this.parse(markdown);
      for (const child of content.children) {
        if (child.type === 'heading' && child.children[0].type === 'inlineCode')
          child.data = { hProperties: { id: child.children[0].value } };
      }
      embedSource(file, node, markdown, content.children);
      tree.children[index] = { ...content, position: node.position } as Nodes as typeof node;
    }
  };
}

async function load(file: VFile): Promise<Schemas> {
  const json = path.join(file.cwd, 'lib/schemas.json');
  // Rebuild the page when the JSON changes, like remarkInclude does for included files.
  (file.data._compiler as { addDependency(path: string): void } | undefined)?.addDependency(json);
  return JSON.parse(await readFile(json, 'utf8'));
}

function render({ columns, shared, sharedFields, sources }: Schemas, of: string) {
  if (of === 'columns') return definitions('列', columns);
  if (of === 'shared') return Object.entries(shared).map(([name, description]) => {
    const rows = Object.entries(sharedFields)
      .filter(([key]) => key.startsWith(name + '.'))
      .map(([key, text]) => [code(key.slice(name.length + 1)), escape(text)]);
    return ['### ' + code(name), escape(description), table(['字段', '说明'], rows)].join('\n\n');
  }).join('\n\n');
  if (!sources[of]) throw new Error(`lib/schemas.json has no source "${of}"`);
  return [
    '各表都有的列见[公共列](/docs/overview/storage#公共列)，每个分段都带的表见[内置表](/docs/overview/storage#内置表)。',
    ...sources[of].map(renderKind),
  ].join('\n\n');
}

function code(name: string) {
  return '`' + name + '`';
}

function definitions(header: string, entries: Record<string, string>) {
  return table([header, '说明'], Object.entries(entries).map(([name, text]) => [code(name), escape(text)]));
}

function renderKind(kind: Kind) {
  const key = kind.keyMeaning && `，\`key\`：${escape(kind.keyMeaning)}`;
  return [
    `### \`${kind.name}\``,
    escape(kind.description),
    `- 结构：${shapes[kind.shape] ?? kind.shape}${key}${kind.limitations && `\n- 限制：${escape(kind.limitations)}`}`,
    table(['字段', '类型', '说明'], kind.fields.map((field) => [
      `\`${field.name}\``,
      field.sqlType + (field.notNull ? ' <br />必填' : ''),
      describe(field, kind.fields),
    ])),
  ].join('\n\n');
}

function describe(field: Field, fields: Field[]) {
  const together = fields.filter((f) => f !== field && f.together && f.together === field.together);
  const notes = [
    field.unit && `单位：\`${field.unit}\``,
    field.emptyMeaning && `明确为空：${escape(field.emptyMeaning)}`,
    field.channel && `通道：\`${field.channel}\``,
    together.length > 0 && `一起变更：${together.map((f) => `\`${f.name}\``).join('、')}`,
  ].filter(Boolean);
  return [escape(field.description), ...notes].join(' <br />');
}

function table(header: string[], rows: string[][]) {
  return [header, header.map(() => '---'), ...rows].map((row) => `| ${row.join(' | ')} |`).join('\n');
}

/** Plain text as inline MDX. Code spans stay code; inside them only `|` would end a table cell. */
function escape(text: string) {
  return text
    .split(/(`[^`]+`)/)
    .map((part, i) => (i % 2 ? part.replaceAll('|', '\\|') : part.replace(/[\\<{*[|~]/g, '\\$&')))
    .join('');
}
