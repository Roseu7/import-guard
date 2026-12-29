const copy = document.getElementById('copy');
const url = document.getElementById('url');
const feedback = document.getElementById('status');

copy.hidden = false;
copy.addEventListener('click', async () => {
  try {
    await navigator.clipboard.writeText(url.textContent);
    feedback.textContent = 'URLをコピーしました。';
  } catch {
    window.getSelection()?.selectAllChildren(url);
    feedback.textContent = 'コピーできませんでした。上のURLを手動でコピーしてください。';
  }
});
