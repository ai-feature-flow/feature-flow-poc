import type { ComponentChildren } from "preact";
import { Marked, type MarkedToken, type Token, type Tokens } from "marked";
import * as links from "../app/links";

// Markdown as elements: marked reads it into tokens and this builds each element from them, every value as text (never
// marked's own HTML output); a link only for http, https and mailto (app/links.ts), opened in a new tab without an opener or
// a referrer. The documents come from agents, so nothing in one may be hidden: raw HTML and link definitions are not read as
// such, and stay text. A bare address is a link only when it is an http(s) URL: marked would also link `package@1.2.3` as mail.
const reader = new Marked({
  tokenizer: {
    html: () => undefined,
    tag: () => undefined,
    def: () => undefined,
    url: text => (/^https?:/i.test(text) ? false : undefined), // false: marked reads it as it does by default
  },
});

/** A Markdown document, formatted. */
export function Markdown({ source }: { source: string }) {
  return <div class="ff-md">{render(reader.lexer(source))}</div>;
}

const render = (tokens: Token[]): ComponentChildren[] => (tokens as MarkedToken[]).map(element);

/** An item that is one paragraph shows its text without the paragraph's margins; in any other, each text is a paragraph. */
function listItem(tokens: MarkedToken[]): ComponentChildren {
  const blocks = tokens.filter(t => t.type !== "space");
  // A tight task's box is a token of its own before its text: it is part of the text, shown as written.
  if (blocks[0]?.type === "checkbox" && blocks[1]?.type === "text") {
    const [box, text] = blocks.splice(0, 2) as [Tokens.Checkbox, Tokens.Text];
    blocks.unshift({ ...text, tokens: [box, ...(text.tokens ?? [text])] });
  }
  if (blocks.length === 1 && (blocks[0].type === "paragraph" || blocks[0].type === "text")) return render(blocks[0].tokens ?? blocks);
  return blocks.map((t, i) => (t.type === "text" ? <p key={i}>{render(t.tokens ?? [t])}</p> : element(t, i)));
}

function element(token: MarkedToken, key: number): ComponentChildren {
  switch (token.type) {
    case "heading": {
      const Heading = `h${token.depth}` as "h1";
      return <Heading key={key}>{render(token.tokens)}</Heading>;
    }
    case "paragraph":
      return <p key={key}>{render(token.tokens)}</p>;
    case "code":
      return (
        <pre key={key} class="ff-md-code" data-language={token.lang?.split(/\s/)[0] || undefined}>
          <code>{token.text}</code>
        </pre>
      );
    case "blockquote":
      return <blockquote key={key}>{render(token.tokens)}</blockquote>;
    case "list": {
      const items = token.items.map((item, i) => <li key={i}>{listItem(item.tokens as MarkedToken[])}</li>);
      return token.ordered ? (
        <ol key={key} start={token.start === 1 ? undefined : Number(token.start)}>
          {items}
        </ol>
      ) : (
        <ul key={key}>{items}</ul>
      );
    }
    case "table":
      return (
        <table key={key} class="ff-doc-table">
          <thead>
            <tr>
              {token.header.map((cell, c) => (
                <th key={c} style={cell.align ? { textAlign: cell.align } : undefined}>
                  {render(cell.tokens)}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {token.rows.map((row, r) => (
              <tr key={r}>
                {row.map((cell, c) => (
                  <td key={c} style={cell.align ? { textAlign: cell.align } : undefined}>
                    {render(cell.tokens)}
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
        </table>
      );
    case "hr":
      return <hr key={key} />;
    case "strong":
      return <strong key={key}>{render(token.tokens)}</strong>;
    case "em":
      return <em key={key}>{render(token.tokens)}</em>;
    case "del":
      return <del key={key}>{render(token.tokens)}</del>;
    case "codespan":
      return <code key={key}>{token.text}</code>;
    case "br":
      return <br key={key} />;
    case "link":
    case "image":
      // A refused link keeps its text: all of <scheme:...>, the label of [label](url).
      if (!links.isWeb(token.href)) return token.type === "link" && token.autolink ? token.raw : render(token.tokens);
      return (
        <a key={key} href={links.web(token.href)} target="_blank" rel="noopener noreferrer">
          {render(token.tokens)}
        </a>
      );
    case "text":
      return token.tokens ? render(token.tokens) : token.text;
    case "escape":
      return token.text;
    case "space":
      return null;
    default:
      return token.raw;
  }
}
