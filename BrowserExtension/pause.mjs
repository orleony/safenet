const detail = document.getElementById('pause-detail');
let resumable;

function manual() {
  detail.textContent = 'Для этой вкладки нет сохранённого адреса. Откройте нужный сайт вручную.';
}

function render(status) {
  if (status.ruleError) {
    detail.textContent = 'Chrome не подтвердил сетевые правила. Проверьте расширение SafeNet.';
  } else if (status.armed && status.state === 'unavailable') {
    detail.textContent = 'Связь с SafeNet потеряна. Вкладка откроется автоматически после восстановления защиты.';
  } else {
    detail.textContent = 'Вкладка откроется автоматически, когда SafeNet разрешит запросы.';
  }
  if (resumable === false || !location.hash) manual();
}

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'session' && changes.protectionStatus?.newValue) render(changes.protectionStatus.newValue);
});
void chrome.runtime.sendMessage({ type: 'status' }).then(response => {
  if (!response?.status) throw new Error('Состояние расширения недоступно');
  resumable = response.resumable;
  render(response.status);
}).catch(() => {
  detail.textContent = 'Проверьте состояние расширения SafeNet.';
});
