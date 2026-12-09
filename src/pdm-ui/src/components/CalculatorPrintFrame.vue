<script setup lang="ts">
import logo from '../assets/upton-nav-lockup.svg?inline'
defineProps<{printing:boolean;company?:string;title:string;meta:string[];documentNumber?:string}>()
</script>
<template>
<template v-if="printing">
  <table class="ct-paper-pages" role="presentation">
    <thead><tr><td><header class="ct-paper-header"><div class="ct-paper-heading"><img :src="logo" alt="UPTON"/><h1>{{title}}</h1><time>生成日期　{{new Date().toLocaleDateString('zh-CN')}}</time></div>
      <div class="ct-paper-page-meta" :class="{ 'has-document-number': documentNumber }">
        <b v-for="(v,i) in meta" :key="i">{{v}}</b>
        <span v-if="documentNumber" class="ct-paper-document-number">{{ documentNumber }}</span>
      </div>
    </header></td></tr></thead>
    <tbody><tr><td><slot/></td></tr></tbody>
  </table>
  <div class="ct-paper-watermarks" aria-hidden="true"><span v-for="i in 16" :key="i">{{company||'PLM'}}</span></div>
</template>
<slot v-else/>
</template>
