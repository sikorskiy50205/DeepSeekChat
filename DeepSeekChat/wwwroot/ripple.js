/**
 * Ресайз левой панели через перетаскивание ручки-перегородки.
 * Минимум 250px, максимум 450px.
 */
(function() {
  'use strict';

  var handle = document.getElementById('resizeHandle');
  var leftPanel = document.getElementById('leftPanel');

  if (!handle || !leftPanel) return;

  var isResizing = false;
  var startX = 0;
  var startWidth = 0;

  handle.addEventListener('mousedown', function(e) {
    isResizing = true;
    startX = e.clientX;
    startWidth = leftPanel.offsetWidth;
    document.body.style.cursor = 'col-resize';
    document.body.style.userSelect = 'none';
    e.preventDefault();
  });

  document.addEventListener('mousemove', function(e) {
    if (!isResizing) return;
    var delta = e.clientX - startX;
    var newWidth = startWidth + delta;
    // Ограничения: 250–450px
    if (newWidth < 250) newWidth = 250;
    if (newWidth > 450) newWidth = 450;
    leftPanel.style.width = newWidth + 'px';
  });

  document.addEventListener('mouseup', function() {
    if (!isResizing) return;
    isResizing = false;
    document.body.style.cursor = '';
    document.body.style.userSelect = '';
  });
})();
