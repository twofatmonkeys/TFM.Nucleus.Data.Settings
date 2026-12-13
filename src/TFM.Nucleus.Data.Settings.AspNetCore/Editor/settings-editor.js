/* The settings editor the <settings-editor>, <settings-section> and <user-settings> tag helpers
   start. No dependencies and no build step. Every node is made with el(): nothing here assigns
   markup, so a stored value can never be read as HTML. */
(function () {
  'use strict';

  function el(tag, className, text) {
    var node = document.createElement(tag);
    if (className) { node.className = className; }
    if (text !== undefined && text !== null) { node.appendChild(document.createTextNode(String(text))); }
    return node;
  }

  function clear(node) {
    while (node.firstChild) { node.removeChild(node.firstChild); }
  }

  function newId() {
    return 'tfm-setting-' + Math.random().toString(36).slice(2);
  }

  function start(root) {
    if (root.getAttribute('data-ready')) { return; }
    root.setAttribute('data-ready', '1');

    var source = root.querySelector('script[type="application/json"]');
    if (!source) { return; }
    var config = JSON.parse(source.textContent);
    var css = config.css;
    var forUser = config.mode === 'user';
    var scope = config.scope || '';
    var scopes = el('div', css.field);
    var nav = el('div', css.nav);
    var notice = el('div');
    var body = el('div');
    var current = null;
    root.appendChild(scopes);
    root.appendChild(nav);
    root.appendChild(notice);
    root.appendChild(body);

    function say(className, lines) {
      clear(notice);
      if (!lines || !lines.length) { return; }
      var box = el('div', className);
      box.setAttribute('role', 'alert');
      lines.forEach(function (line) { box.appendChild(el('div', null, line)); });
      notice.appendChild(box);
    }

    function call(method, path, payload) {
      var options = { method: method, credentials: 'same-origin', headers: { 'Accept': 'application/json' } };
      if (payload) {
        options.headers['Content-Type'] = 'application/json';
        options.headers[config.header] = '1';
        options.body = JSON.stringify(payload);
      }
      return fetch(config.apiBase + path, options).then(function (response) {
        return response.text().then(function (text) {
          var data = null;
          try { data = text ? JSON.parse(text) : null; } catch (ignored) { data = null; }
          if (response.ok) { return data; }
          var failure = new Error((data && data.message) || ('The request failed (' + response.status + ').'));
          failure.lines = data && data.errors && data.errors.length ? data.errors : [failure.message];
          throw failure;
        });
      });
    }

    // A user's own endpoints take no scope: it is whoever is signed in.
    function sectionPath(name) {
      var path = '/section?name=' + encodeURIComponent(name);
      return forUser || !scope ? path : path + '&scope=' + encodeURIComponent(scope);
    }

    function open(name) {
      say();
      call('GET', sectionPath(name)).then(show, function (failure) { say(css.alertError, failure.lines); });
    }

    function save(changes, message) {
      if (!changes.length) { say(css.alertInfo, ['Nothing has changed.']); return; }
      call('POST', sectionPath(current.name), { changes: changes }).then(function (view) {
        show(view);
        say(css.alertSuccess, [view.requiresRestart && !forUser ? message + ' It applies when the application next restarts.' : message]);
      }, function (failure) { say(css.alertError, failure.lines); });
    }

    function control(field) {
      var input;
      var options = null;
      if (field.isSecret) {
        input = el('input', css.input);
        input.type = 'password';
        input.autocomplete = 'new-password';
        input.placeholder = field.hasValue ? 'Set. Type to replace it.' : 'Not set';
        return input;
      }
      if (field.kind === 'Boolean') { options = ['true', 'false']; }
      if (field.kind === 'Choice') { options = field.choices; }
      if (options) {
        input = el('select', css.select);
        var unset = el('option', null, field.defaultValue ? 'Default (' + field.defaultValue + ')' : 'Not set');
        unset.value = '';
        input.appendChild(unset);
        options.forEach(function (choice) {
          var option = el('option', null, choice);
          option.value = choice;
          input.appendChild(option);
        });
        input.value = options.filter(function (choice) {
          return field.value !== null && choice.toLowerCase() === String(field.value).toLowerCase();
        })[0] || '';
        return input;
      }
      if (field.kind === 'List') {
        input = el('textarea', css.input);
        input.rows = 4;
      } else {
        input = el('input', css.input);
        input.type = field.kind === 'Integer' || field.kind === 'Decimal' ? 'number' : 'text';
        if (field.kind === 'Decimal') { input.step = 'any'; }
      }
      input.value = field.value === null ? '' : field.value;
      if (field.defaultValue) { input.placeholder = field.defaultValue; }
      return input;
    }

    function show(view) {
      current = view;
      clear(body);
      Array.prototype.forEach.call(nav.children, function (link) {
        link.className = link.getAttribute('data-name') === view.name ? css.navLink + ' ' + css.navLinkActive : css.navLink;
      });

      var form = el('form');
      form.noValidate = true;
      form.appendChild(el('div', css.heading, view.title));
      var edits = [];

      view.fields.forEach(function (field) {
        var row = el('div', css.field);
        var label = el('label', css.label, field.label);
        label.appendChild(el('span', field.source === 'Database' ? css.badgeStored : css.badge, field.sourceName));
        if (field.isSecret) { label.appendChild(el('span', css.badge, 'Secret')); }
        var input = control(field);
        input.id = newId();
        label.htmlFor = input.id;
        row.appendChild(label);
        row.appendChild(input);

        var help = [field.key];
        if (field.description) { help.unshift(field.description); }
        if (field.defaultValue && field.kind !== 'List') { help.push('Default: ' + field.defaultValue); }
        row.appendChild(el('div', css.help, help.join(' - ')));
        if (field.overriddenBy) {
          row.appendChild(el('div', css.help,
            'The ' + field.overriddenBy.displayName + ' scope stores this setting too, and its value is the one the application reads.'));
        }

        if (field.isStored) {
          var reset = el('button', css.button, 'Clear stored value');
          reset.type = 'button';
          reset.addEventListener('click', function () {
            save([{ key: field.key, value: null }], 'Cleared ' + field.label + '.');
          });
          row.appendChild(reset);
        } else if (field.canCopy) {
          // The value another source supplies (an environment variable, say) is stored in this scope
          // by the server, which reads it there: a secret is copied without ever being shown.
          var scopeName = (view.scope && view.scope.displayName) || 'this scope';
          var copy = el('button', css.button, 'Copy to ' + scopeName);
          copy.type = 'button';
          copy.title = 'Stores the value ' + field.sourceName + ' supplies in this scope, so it can be removed from there.';
          copy.addEventListener('click', function () {
            save([{ key: field.key, fromConfiguration: true }],
              'Copied ' + field.label + ' from ' + field.sourceName + ' to the ' + scopeName + ' scope. It can now be removed from ' + field.sourceName + '.');
          });
          row.appendChild(copy);
        }

        edits.push({ field: field, input: input, initial: input.value });
        form.appendChild(row);
      });

      // A path that is no property of the section's class: a dictionary entry, say. Not for a
      // user's own page, where only what the host opened can be stored.
      var extraName = null;
      var extraValue = null;
      var extraSecret = null;
      if (!forUser) {
        var extra = el('div', css.field);
        var extraTitle = el('label', css.label, 'Add a setting by path');
        extraName = el('input', css.input);
        extraName.id = newId();
        extraName.placeholder = view.name + ':';
        extraTitle.htmlFor = extraName.id;
        extraValue = el('input', css.input);
        extraValue.placeholder = 'Value';
        extraValue.setAttribute('aria-label', 'Value');
        var extraCheck = el('div', css.check);
        extraSecret = el('input', css.checkInput);
        extraSecret.type = 'checkbox';
        extraSecret.id = newId();
        var extraLabel = el('label', css.checkLabel, 'Secret');
        extraLabel.htmlFor = extraSecret.id;
        extraCheck.appendChild(extraSecret);
        extraCheck.appendChild(extraLabel);
        extra.appendChild(extraTitle);
        extra.appendChild(extraName);
        extra.appendChild(extraValue);
        extra.appendChild(extraCheck);
        form.appendChild(extra);
      }

      var submit = el('button', css.buttonPrimary, 'Save');
      submit.type = 'submit';
      form.appendChild(submit);

      form.addEventListener('submit', function (event) {
        event.preventDefault();
        var changes = [];
        edits.forEach(function (edit) {
          var value = edit.input.value;
          if (value === edit.initial) { return; }
          if (value !== '') { changes.push({ key: edit.field.key, value: value }); }
          else if (edit.field.isStored) { changes.push({ key: edit.field.key, value: null }); }
        });
        var name = extraName ? extraName.value.replace(/^[\s:]+|[\s:]+$/g, '') : '';
        if (name) { changes.push({ key: view.name + ':' + name, value: extraValue.value, isSecret: extraSecret.checked }); }
        save(changes, 'Saved.');
      });

      body.appendChild(form);
    }

    // The scope being edited: a picker over the scopes the application reads, unless the page pinned one.
    function offerScopes(choices) {
      clear(scopes);
      if (forUser || config.scope || !choices || choices.length < 2) { return; }
      var label = el('label', css.label, 'Scope');
      var picker = el('select', css.select);
      picker.id = newId();
      label.htmlFor = picker.id;
      choices.forEach(function (choice) {
        var option = el('option', null, choice.name);
        option.value = choice.value;
        picker.appendChild(option);
      });
      scope = choices[0].value;
      picker.value = scope;
      picker.addEventListener('change', function () {
        scope = picker.value;
        if (current) { open(current.name); }
      });
      scopes.appendChild(label);
      scopes.appendChild(picker);
    }

    call('GET', '?sections=' + encodeURIComponent((config.sections || []).join(','))).then(function (list) {
      clear(nav);
      if (!list.sections.length) {
        say(css.alertInfo, [forUser ? 'There are no settings of your own to change.' : 'No settings sections are registered.']);
        return;
      }
      offerScopes(list.scopes);
      if (list.sections.length > 1) {
        list.sections.forEach(function (section) {
          var link = el('button', css.navLink, section.title);
          link.type = 'button';
          link.setAttribute('data-name', section.name);
          link.addEventListener('click', function () { open(section.name); });
          nav.appendChild(link);
        });
      }
      open(list.sections[0].name);
    }, function (failure) { say(css.alertError, failure.lines); });
  }

  function startAll() {
    Array.prototype.forEach.call(document.querySelectorAll('[data-tfm-settings]'), start);
  }

  if (document.readyState === 'loading') { document.addEventListener('DOMContentLoaded', startAll); }
  startAll();
})();
