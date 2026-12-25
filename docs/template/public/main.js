export default {
  iconLinks: [
    { icon: 'github', href: 'https://github.com/Ayman-Elfaki/Ryoiki', title: 'GitHub' },
  ],
  mermaid: {
    flowchart: { nodeSpacing: 28, rankSpacing: 36, padding: 10, wrappingWidth: 170 },
    sequence: { wrap: true, width: 120, actorMargin: 28, messageMargin: 28, noteMargin: 8, mirrorActors: false },
  },
}

// A diagram shrinks to the width of the page, but only as long as it can be read. Then its block scrolls.
const smallest = 0.75

const keepReadable = () => {
  for (const svg of document.querySelectorAll('.mermaid > svg:not([data-sized])')) {
    const width = svg.viewBox.baseVal?.width
    if (width > 0) {
      svg.style.minWidth = `${Math.round(width * smallest)}px`
      svg.dataset.sized = ''
    }
  }
}

new MutationObserver(keepReadable).observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['viewBox'] })
