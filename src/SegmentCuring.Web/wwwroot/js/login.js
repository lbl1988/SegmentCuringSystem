// 登录页增强：密码可见性切换 + 用户名记忆/自动补全。
// 密码本身不落本地存储，交给浏览器密码管理器（autocomplete=current-password）。
(function () {
    'use strict';

    var STORAGE_KEY = 'curing.login.users';
    var MAX_USERS = 5;

    function readUsers() {
        try {
            var raw = JSON.parse(localStorage.getItem(STORAGE_KEY) || '[]');
            return Array.isArray(raw) ? raw.filter(function (u) { return typeof u === 'string' && u; }) : [];
        } catch (e) {
            return [];
        }
    }

    function saveUser(name) {
        var users = readUsers().filter(function (u) { return u !== name; });
        users.unshift(name);
        try {
            localStorage.setItem(STORAGE_KEY, JSON.stringify(users.slice(0, MAX_USERS)));
        } catch (e) {
            // 隐私模式等场景写入失败时忽略，不影响登录
        }
    }

    function initLoginPage() {
        var user = document.getElementById('login-user');
        var list = document.getElementById('login-users');
        if (!user) return;

        // Blazor 首帧水合可能清空 JS 填充的 datalist，这里每次都幂等重建
        var users = readUsers();

        // 填充用户名候选，输入首字母即可从下拉中补全
        if (list) {
            list.replaceChildren.apply(list, users.map(function (u) {
                var option = document.createElement('option');
                option.value = u;
                return option;
            }));
        }

        // 记住上次登录账号：空值时自动回填
        if (!user.value && users.length > 0) {
            user.value = users[0];
        }
    }

    // 事件委托：兼容 Blazor 增强导航/组件重渲染后元素被替换的情况
    document.addEventListener('click', function (e) {
        var button = e.target && e.target.closest ? e.target.closest('[data-pwd-toggle]') : null;
        if (!button) return;

        var field = button.closest('.password-field');
        var input = field ? field.querySelector('input') : null;
        if (!input) return;

        var show = input.type === 'password';
        input.type = show ? 'text' : 'password';

        var eye = button.querySelector('.icon-eye');
        var eyeOff = button.querySelector('.icon-eye-off');
        if (eye) eye.style.display = show ? 'none' : '';
        if (eyeOff) eye.style.display = show ? '' : 'none';

        button.setAttribute('aria-label', show ? '隐藏密码' : '显示密码');
        button.setAttribute('title', show ? '隐藏密码' : '显示密码');
        input.focus();
    });

    document.addEventListener('submit', function (e) {
        var form = e.target;
        if (!form || !form.querySelector) return;
        var user = form.querySelector('input[name="userName"]');
        if (user && user.value && user.value.trim()) {
            saveUser(user.value.trim());
        }
    }, true);

    function scheduleInit() {
        initLoginPage();
        // 水合完成时间不确定，多点重试；initLoginPage 幂等，不会覆盖用户输入
        [200, 800, 2000].forEach(function (delay) {
            setTimeout(initLoginPage, delay);
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', scheduleInit);
    } else {
        scheduleInit();
    }

    // 交互兜底：用户聚焦用户名时再补一次（此时一定已完成水合）
    document.addEventListener('focusin', function (e) {
        if (e.target && e.target.id === 'login-user') initLoginPage();
    });

    // Blazor 增强导航后重新初始化（登录页也可能通过客户端路由进入）
    document.addEventListener('enhancedload', scheduleInit);
})();
