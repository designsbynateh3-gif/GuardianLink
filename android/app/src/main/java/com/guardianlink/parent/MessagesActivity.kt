package com.guardianlink.parent

import android.os.Bundle
import android.widget.EditText
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import org.json.JSONObject

class MessagesActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private lateinit var messageInput: EditText
    private lateinit var sendButton: MaterialButton

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_messages)

        api = ApiClient.getInstance(this)
        messageInput = findViewById(R.id.messageInput)
        sendButton = findViewById(R.id.sendButton)

        sendButton.setOnClickListener {
            val message = messageInput.text.toString().trim()
            if (message.isEmpty()) {
                messageInput.error = "Type a message"
                return@setOnClickListener
            }

            sendButton.isEnabled = false
            sendButton.text = "Sending..."

            api.sendCommand("send_message", JSONObject().put("message", message)) { success ->
                runOnUiThread {
                    sendButton.isEnabled = true
                    sendButton.text = "Send to PC"
                    if (success) {
                        messageInput.text.clear()
                        Toast.makeText(this, "Message displayed on computer", Toast.LENGTH_SHORT).show()
                    } else {
                        Toast.makeText(this, "Could not reach the computer", Toast.LENGTH_SHORT).show()
                    }
                }
            }
        }
    }
}
