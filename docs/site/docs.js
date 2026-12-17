// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

(function () {
  'use strict';

  var root = document.documentElement;
  var themeBtn = document.getElementById('theme-toggle');
  if (themeBtn) {
    themeBtn.addEventListener('click', function () {
      var next = root.getAttribute('data-theme') === 'dark' ? 'light' : 'dark';
      root.setAttribute('data-theme', next);
      try {
        localStorage.setItem('mda-docs-theme', next);
      } catch (e) {}
    });
  }

  // 移动端左侧导航抽屉
  var sidebar = document.getElementById('docs-sidebar');
  var backdrop = document.getElementById('sidebar-backdrop');
  var menuOpenBtn = document.getElementById('mobile-menu-toggle');
  var menuCloseBtn = document.getElementById('mobile-menu-close');

  function setDrawerOpen(open) {
    if (!sidebar || !backdrop || !menuOpenBtn) return;
    sidebar.classList.toggle('is-open', open);
    backdrop.hidden = !open;
    menuOpenBtn.setAttribute('aria-expanded', open ? 'true' : 'false');
    document.body.style.overflow = open ? 'hidden' : '';
  }

  if (menuOpenBtn) menuOpenBtn.addEventListener('click', function () { setDrawerOpen(true); });
  if (menuCloseBtn) menuCloseBtn.addEventListener('click', function () { setDrawerOpen(false); });
  if (backdrop) backdrop.addEventListener('click', function () { setDrawerOpen(false); });

  window.addEventListener('resize', function () {
    if (window.innerWidth > 960 && sidebar && sidebar.classList.contains('is-open')) {
      setDrawerOpen(false);
    }
  });

  // 代码块语言标签与一键复制
  var article = document.querySelector('.doc-article');
  if (article) {
    var codeBlocks = article.querySelectorAll('pre > code');
    codeBlocks.forEach(function (codeEl) {
      var pre = codeEl.parentElement;
      if (!pre || pre.parentElement && pre.parentElement.classList.contains('code-frame')) return;

      var lang = '';
      var match = (codeEl.className || '').match(/language-([a-zA-Z0-9_-]+)/);
      if (!match && pre.parentElement && pre.parentElement.parentElement) {
        match = (pre.parentElement.parentElement.className || '').match(/language-([a-zA-Z0-9_-]+)/);
      }
      if (match) lang = match[1].toLowerCase();

      var frame = document.createElement('div');
      frame.className = 'code-frame';

      var toolbar = document.createElement('div');
      toolbar.className = 'code-toolbar';

      var langLabel = document.createElement('span');
      langLabel.className = 'code-lang';
      langLabel.textContent = lang || 'text';

      var copyBtn = document.createElement('button');
      copyBtn.type = 'button';
      copyBtn.className = 'code-copy';
      copyBtn.textContent = '复制';
      copyBtn.addEventListener('click', function () {
        var text = codeEl.innerText || codeEl.textContent || '';
        if (navigator.clipboard && navigator.clipboard.writeText) {
          navigator.clipboard.writeText(text).then(function () {
            copyBtn.textContent = '已复制';
            copyBtn.classList.add('copied');
            setTimeout(function () {
              copyBtn.textContent = '复制';
              copyBtn.classList.remove('copied');
            }, 1600);
          });
        }
      });

      toolbar.appendChild(langLabel);
      toolbar.appendChild(copyBtn);

      var target = pre.parentElement && pre.parentElement.classList.contains('highlight') ? pre.parentElement : pre;
      target.parentNode.insertBefore(frame, target);
      frame.appendChild(toolbar);
      frame.appendChild(target);
    });

    // 右侧本页目录生成与滚动高亮
    var tocAside = document.getElementById('toc-aside');
    var tocNav = document.getElementById('toc-nav');
    if (tocAside && tocNav) {
      var headings = Array.prototype.slice.call(article.querySelectorAll('h2, h3'));
      if (headings.length >= 2) {
        var usedIds = {};
        var links = [];
        headings.forEach(function (h, idx) {
          if (!h.id) {
            var base = 'sec-' + idx;
            h.id = usedIds[base] ? base + '-' + idx : base;
          }
          usedIds[h.id] = true;

          var a = document.createElement('a');
          a.href = '#' + h.id;
          a.textContent = h.textContent.trim();
          a.className = h.tagName === 'H3' ? 'toc-link toc-h3' : 'toc-link';
          tocNav.appendChild(a);
          links.push({ id: h.id, el: h, link: a });
        });
        tocAside.hidden = false;

        var setActive = function (id) {
          links.forEach(function (item) {
            item.link.classList.toggle('is-active', item.id === id);
          });
        };

        if ('IntersectionObserver' in window) {
          var observer = new IntersectionObserver(function (entries) {
            entries.forEach(function (entry) {
              if (entry.isIntersecting) setActive(entry.target.id);
            });
          }, { rootMargin: '-80px 0px -70% 0px', threshold: 0 });
          links.forEach(function (item) { observer.observe(item.el); });
        }
        setActive(links[0].id);
      }
    }
  }

  // 全站即时搜索 (Ctrl+K / Cmd+K / '/')
  var modal = document.getElementById('search-modal');
  var trigger = document.getElementById('search-trigger');
  var searchClose = document.getElementById('search-close');
  var searchBackdrop = document.getElementById('search-backdrop');
  var searchInput = document.getElementById('search-input');
  var searchResults = document.getElementById('search-results');
  var scriptEl = document.querySelector('script[data-search-url]');
  var searchUrl = scriptEl ? scriptEl.getAttribute('data-search-url') : '';
  var searchDocs = null;
  var searchPromise = null;
  var searchLoadFailed = false;
  var activeResultIdx = -1;

  function loadIndex() {
    if (searchDocs) {
      searchLoadFailed = false;
      return Promise.resolve(searchDocs);
    }
    if (searchPromise) return searchPromise;
    if (!searchUrl) {
      searchLoadFailed = true;
      return Promise.resolve([]);
    }
    searchLoadFailed = false;
    searchPromise = fetch(searchUrl)
      .then(function (r) {
        if (!r.ok) throw new Error('HTTP ' + r.status);
        return r.json();
      })
      .then(function (data) {
        if (!Array.isArray(data)) throw new Error('Invalid search index');
        searchDocs = data;
        searchLoadFailed = false;
        searchPromise = null;
        return searchDocs;
      })
      .catch(function () {
        searchPromise = null;
        searchLoadFailed = true;
        return [];
      });
    return searchPromise;
  }

  function escapeHtml(s) {
    return String(s).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  }

  function renderResults(query) {
    if (!searchResults) return;
    if (searchLoadFailed) {
      searchResults.innerHTML = '<p class="search-empty">搜索索引加载失败，请刷新页面后再试。</p>';
      activeResultIdx = -1;
      return;
    }
    var q = (query || '').trim().toLowerCase();
    activeResultIdx = -1;
    if (!q) {
      searchResults.innerHTML = '<p class="search-empty">输入关键词搜索用户指南、Yukiori SDK、构建说明或 API 3 接口名称。</p>';
      return;
    }

    var terms = q.split(/\s+/).filter(Boolean);
    var scored = [];
    (searchDocs || []).forEach(function (doc) {
      var title = (doc.title || '');
      var body = (doc.content || '');
      var titleLower = title.toLowerCase();
      var bodyLower = body.toLowerCase();
      var matchesAll = terms.every(function (t) {
        return titleLower.indexOf(t) !== -1 || bodyLower.indexOf(t) !== -1;
      });
      if (!matchesAll) return;

      var score = 0;
      terms.forEach(function (t) {
        if (titleLower.indexOf(t) !== -1) score += 10;
        if (bodyLower.indexOf(t) !== -1) score += 2;
      });

      var firstIdx = bodyLower.indexOf(terms[0]);
      var start = firstIdx > 40 ? firstIdx - 40 : 0;
      var snippet = (start > 0 ? '…' : '') + body.slice(start, start + 150) + (start + 150 < body.length ? '…' : '');
      scored.push({ doc: doc, score: score, snippet: snippet });
    });

    scored.sort(function (a, b) { return b.score - a.score; });
    if (scored.length === 0) {
      searchResults.innerHTML = '<p class="search-empty">未找到匹配内容，换个关键词试试。</p>';
      return;
    }

    searchResults.innerHTML = scored.slice(0, 12).map(function (item, idx) {
      return '<a class="search-hit' + (idx === 0 ? ' is-selected' : '') + '" href="' + escapeHtml(item.doc.url) + '">' +
        '<span class="search-hit-title">' + escapeHtml(item.doc.title) + '</span>' +
        '<span class="search-hit-snippet">' + escapeHtml(item.snippet) + '</span>' +
        '</a>';
    }).join('');
    activeResultIdx = 0;
  }

  function openSearch() {
    if (!modal || !searchInput) return;
    modal.hidden = false;
    document.body.style.overflow = 'hidden';
    searchInput.value = '';
    searchResults.innerHTML = '<p class="search-empty">正在加载索引…</p>';
    searchInput.focus();
    loadIndex().then(function () {
      renderResults(searchInput.value);
    });
  }

  function closeSearch() {
    if (!modal) return;
    modal.hidden = true;
    document.body.style.overflow = '';
  }

  function moveSelection(delta) {
    if (!searchResults) return;
    var items = searchResults.querySelectorAll('.search-hit');
    if (items.length === 0) return;
    if (activeResultIdx >= 0 && items[activeResultIdx]) items[activeResultIdx].classList.remove('is-selected');
    activeResultIdx = (activeResultIdx + delta + items.length) % items.length;
    items[activeResultIdx].classList.add('is-selected');
    items[activeResultIdx].scrollIntoView({ block: 'nearest' });
  }

  if (trigger) trigger.addEventListener('click', openSearch);
  if (searchClose) searchClose.addEventListener('click', closeSearch);
  if (searchBackdrop) searchBackdrop.addEventListener('click', closeSearch);
  if (searchInput) {
    searchInput.addEventListener('input', function () {
      renderResults(searchInput.value);
    });
    searchInput.addEventListener('keydown', function (e) {
      if (e.key === 'ArrowDown') { e.preventDefault(); moveSelection(1); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); moveSelection(-1); }
      else if (e.key === 'Enter') {
        var selected = searchResults.querySelector('.search-hit.is-selected');
        if (selected) { e.preventDefault(); window.location.href = selected.getAttribute('href'); }
      }
    });
  }

  document.addEventListener('keydown', function (e) {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
      e.preventDefault();
      if (modal && !modal.hidden) closeSearch();
      else openSearch();
      return;
    }
    if (e.key === '/' && !e.ctrlKey && !e.metaKey && !e.altKey) {
      var target = e.target;
      var tag = target && target.tagName ? target.tagName.toUpperCase() : '';
      var isEditable = (target && target.isContentEditable) || tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT';
      if (!isEditable && (!modal || modal.hidden)) {
        e.preventDefault();
        openSearch();
        return;
      }
    }
    if (e.key === 'Escape') {
      if (modal && !modal.hidden) closeSearch();
      else setDrawerOpen(false);
    }
  });
})();
