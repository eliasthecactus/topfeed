<script setup>
import { onMounted, ref, watch } from 'vue';
import { useData, withBase } from 'vitepress';

const props = defineProps({ code: { type: String, required: true } });
const { isDark } = useData();
const svg = ref('');
const dialog = ref();
const large = ref('');

function library() {
  window.topFeedMermaid ??= new Promise((resolve, reject) => {
    const script = document.createElement('script');
    script.src = withBase('/lib/mermaid/mermaid.min.js');
    script.onload = () => resolve(window.mermaid);
    script.onerror = reject;
    document.head.append(script);
  });
  return window.topFeedMermaid;
}

async function draw() {
  const mermaid = await library();
  mermaid.initialize({ startOnLoad: false, securityLevel: 'strict', theme: isDark.value ? 'dark' : 'neutral' });
  window.topFeedDiagram = (window.topFeedDiagram ?? 0) + 1;
  svg.value = (await mermaid.render(`diagram-${window.topFeedDiagram}`, decodeURIComponent(props.code))).svg;
}

/** A wide diagram is small in the column of the text: a click shows it in full size. */
function enlarge() {
  const width = /viewBox="[\d.-]+ [\d.-]+ ([\d.]+)/.exec(svg.value)?.[1];
  large.value = svg.value.replace(/<svg ([^>]*?)width="100%"/, `<svg $1width="${width}"`).replace(/max-width: [\d.]+px;/, '');
  dialog.value.showModal();
}

onMounted(draw);
watch(isDark, draw);
</script>

<template>
  <div class="diagram">
    <button type="button" title="Show the diagram in full size" @click="enlarge" v-html="svg" />
    <dialog ref="dialog" aria-label="Diagram. Press Escape or click to close." @click="dialog.close()" v-html="large" />
  </div>
</template>
